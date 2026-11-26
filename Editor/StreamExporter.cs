using System.Collections.Generic;
using System.IO;
using UdonSharp;
using UdonSharpEditor;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.SceneManagement;
using VRC.SDKBase;

namespace LogicCuteGuy.StreamData.Editor
{
    /// <summary>
    /// Export Stream: writes each colour texture of <see cref="Udon.StreamData.streamMaterials"/> as a PNG
    /// (longest side ≤ 2048, VRChat's limit) into "&lt;scene&gt;_StreamData/Export~", saves a small fallback copy as
    /// "Stream_*.asset", and bakes URLs, targets and distance bounds into the component.
    /// </summary>
    public static class StreamExporter
    {
        public const int MaxSize = 2048;
        /// <summary>Brightest lightmap value a streamed RGBM PNG can hold.</summary>
        public const float RgbmRange = 16f;
        /// <summary>
        /// Whether VRCImageDownloader textures are sampled without sRGB decoding. Measured in the editor play test:
        /// they are sRGB, so the decode shader takes the sampled rgb as is.
        /// </summary>
        public const bool DownloadsAreLinear = false;
        public const string DecodeMaterialPath = "Packages/com.logiccuteguy.streamdata/Runtime/Shaders/LightmapDecode.mat";
        public const string CropMaterialPath = "Packages/com.logiccuteguy.streamdata/Runtime/Shaders/AtlasCrop.mat";
        private const string FallbackPrefix = "Stream_";
        // No extensions on the host: the files aren't obviously images or data to someone browsing it. VRChat reads
        // them by content, not name.
        public const string ManifestFile = "manifest";

        private static string AssetDir(string scenePath) =>
            Path.GetDirectoryName(scenePath).Replace('\\', '/') + "/" + Path.GetFileNameWithoutExtension(scenePath) + "_StreamData";

        /// <summary>Full path of the folder Export Stream writes for the scene (upload its contents to Base Url).</summary>
        public static string ExportDir(string scenePath) => Path.GetFullPath(AssetDir(scenePath) + "/Export~");

        /// <summary>Full path of the folder Package for Host writes its zips to.</summary>
        public static string PackageDir(string scenePath) => Path.GetFullPath(AssetDir(scenePath) + "/Package~");

        public static string Export(Udon.StreamData stream)
        {
            string scenePath = stream.gameObject.scene.path;
            if (string.IsNullOrEmpty(scenePath)) throw new System.InvalidOperationException("Save the scene first.");
            string dir = AssetDir(scenePath);
            if (!AssetDatabase.IsValidFolder(dir)) AssetDatabase.CreateFolder(Path.GetDirectoryName(dir), Path.GetFileName(dir));
            string exportDir = ExportDir(scenePath);
            if (Directory.Exists(exportDir))
                foreach (string f in Directory.GetFiles(exportDir))
                    File.Delete(f); // also files of older exports that had extensions
            Directory.CreateDirectory(exportDir);
            foreach (string guid in AssetDatabase.FindAssets(FallbackPrefix, new[] { dir }))
            {
                string p = AssetDatabase.GUIDToAssetPath(guid);
                if (Path.GetFileName(p).StartsWith(FallbackPrefix)) AssetDatabase.DeleteAsset(p);
            }

            // Group the targets by texture so a texture shared by several materials downloads once.
            var textures = new List<Texture2D>();
            var targets = new Dictionary<Texture2D, List<KeyValuePair<Material, string>>>();
            int fallbackSize = Mathf.Max(4, stream.fallbackSize);
            // Maps the build strips aren't worth a download.
            List<IStreamExtension> extensions = Extensions();
            if (stream.streamMaterials != null)
                foreach (Material m in stream.streamMaterials)
                {
                    if (m == null) continue;
                    foreach (string prop in m.GetTexturePropertyNames())
                    {
                        if (extensions.Exists(x => x.SkipSlot(stream, prop))) continue;
                        var tex = m.GetTexture(prop) as Texture2D;
                        if (tex == null || Mathf.Max(tex.width, tex.height) <= fallbackSize) continue;
                        var importer = AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(tex)) as TextureImporter;
                        if (importer == null || importer.textureType != TextureImporterType.Default || !importer.sRGBTexture)
                        {
                            // ponytail: colour textures only; downloaded images are sRGB RGBA32, so normal maps and
                            // linear masks would decode wrong. Stream them once there is a linear decode path.
                            Debug.LogWarning("[StreamData] Not streamed (only sRGB Default textures from files): " + m.name + "." + prop + " = " + tex.name, m);
                            continue;
                        }
                        if (!targets.TryGetValue(tex, out var list))
                        {
                            list = new List<KeyValuePair<Material, string>>();
                            targets[tex] = list;
                            textures.Add(tex);
                        }
                        list.Add(new KeyValuePair<Material, string>(m, prop));
                    }
                }

            Renderer[] renderers = SceneRenderers(stream.gameObject.scene);
            var lightmaps = new List<Texture2D>();
            var lightmapUsers = new List<List<Renderer>>();
            if (stream.streamLightmaps) FindLightmaps(stream, renderers, lightmaps, lightmapUsers);
            int n = textures.Count + lightmaps.Count;
            var urls = new VRCUrl[n];
            var backups = new VRCUrl[n];
            var fallbacks = new Texture2D[n];
            var start = new int[n + 1];
            var mats = new List<Material>();
            var props = new List<string>();
            var centers = new Vector3[n];
            var extents = new Vector3[n];
            var isLightmap = new bool[n];
            var rendererStart = new int[n + 1];
            var lightmapRenderers = new List<Renderer>();
            string baseUrl = stream.baseUrl ?? "";
            string backupUrl = stream.backupBaseUrl ?? "";
            if (n > 0 && baseUrl.Length == 0) Debug.LogWarning("[StreamData] Base Url is empty; set it and export again before uploading.", stream);
            long pngBytes = 0;
            long fallbackBytes = 0;
            var fulls = new Texture2D[textures.Count];
            var files = new string[textures.Count];
            var pages = new int[n];
            var rects = new Vector4[n];
            for (int e = 0; e < n; e++) pages[e] = -1;

            for (int e = 0; e < textures.Count; e++)
            {
                Texture2D tex = textures[e];
                string path = AssetDatabase.GetAssetPath(tex);
                string file = Sanitize(tex.name) + "_" + AssetDatabase.AssetPathToGUID(path).Substring(0, 8);

                Texture2D full = LoadSource(path, tex, Mathf.Clamp(stream.maxStreamSize, fallbackSize, MaxSize));
                fulls[e] = full;
                files[e] = file;

                Texture2D small = Resize(full, fallbackSize, true);
                small.name = FallbackPrefix + Path.GetFileNameWithoutExtension(file);
                small.wrapMode = tex.wrapMode;
                small.filterMode = tex.filterMode;
                AssetDatabase.CreateAsset(small, dir + "/" + small.name + ".asset");
                fallbacks[e] = small;
                fallbackBytes += small.GetRawTextureData().Length;
                start[e] = mats.Count;
                var users = new HashSet<Material>();
                foreach (var t in targets[tex])
                {
                    mats.Add(t.Key);
                    props.Add(t.Value);
                    users.Add(t.Key);
                }
                UsersBounds(renderers, users, stream.transform.position, out centers[e], out extents[e]);
            }

            // Textures sharing an atlas page download as one image (VRChat allows one per 5 s); a texture alone on its
            // page keeps its own file.
            var sizes = new Vector2Int[fulls.Length];
            for (int e = 0; e < fulls.Length; e++) sizes[e] = new Vector2Int(fulls[e].width, fulls[e].height);
            int pageCount = PackPages(sizes, MaxSize, out int[] packed, out RectInt[] px, out Vector2Int[] pageSizes);
            var onPage = new int[pageCount];
            foreach (int p in packed) onPage[p]++;
            int atlasPages = 0;
            for (int p = 0; p < pageCount; p++)
            {
                if (onPage[p] < 2) continue;
                var page = new Texture2D(pageSizes[p].x, pageSizes[p].y, TextureFormat.RGBA32, false);
                page.SetPixels32(new Color32[pageSizes[p].x * pageSizes[p].y]);
                for (int e = 0; e < fulls.Length; e++)
                {
                    if (packed[e] != p) continue;
                    RectInt r = px[e];
                    page.SetPixels32(r.x, r.y, r.width, r.height, fulls[e].GetPixels32());
                    pages[e] = atlasPages;
                    rects[e] = new Vector4((float)r.x / page.width, (float)r.y / page.height, (float)r.width / page.width, (float)r.height / page.height);
                }
                byte[] png = page.EncodeToPNG();
                Object.DestroyImmediate(page);
                string file = PageFile(png);
                File.WriteAllBytes(Path.Combine(exportDir, file), png);
                pngBytes += png.Length;
                for (int e = 0; e < fulls.Length; e++)
                    if (packed[e] == p) files[e] = file;
                atlasPages++;
            }
            for (int e = 0; e < fulls.Length; e++)
            {
                if (pages[e] < 0)
                {
                    byte[] png = fulls[e].EncodeToPNG();
                    files[e] = PageFile(png);
                    File.WriteAllBytes(Path.Combine(exportDir, files[e]), png);
                    pngBytes += png.Length;
                }
                Object.DestroyImmediate(fulls[e]);
                urls[e] = new VRCUrl(baseUrl + files[e]);
                backups[e] = new VRCUrl(backupUrl.Length > 0 ? backupUrl + files[e] : "");
            }

            for (int k = 0; k < lightmaps.Count; k++)
            {
                int e = textures.Count + k;
                string path = AssetDatabase.GetAssetPath(lightmaps[k]);
                Texture2D hdr = ReadLightmapHdr(path);
                byte[] png = EncodeRgbmTexture(hdr).EncodeToPNG();
                string file = PageFile(png);
                Object.DestroyImmediate(hdr);
                File.WriteAllBytes(Path.Combine(exportDir, file), png);
                pngBytes += png.Length;

                if (stream.lightmapShipSize > 0)
                {
                    var importer = (TextureImporter)AssetImporter.GetAtPath(path);
                    if (importer.maxTextureSize != stream.lightmapShipSize)
                    {
                        importer.maxTextureSize = stream.lightmapShipSize;
                        importer.SaveAndReimport();
                    }
                }
                Texture2D shipped = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                fallbacks[e] = shipped;
                fallbackBytes += UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(shipped);

                urls[e] = new VRCUrl(baseUrl + file);
                backups[e] = new VRCUrl(backupUrl.Length > 0 ? backupUrl + file : "");
                start[e] = mats.Count;
                isLightmap[e] = true;
                rendererStart[e] = lightmapRenderers.Count;
                lightmapRenderers.AddRange(lightmapUsers[k]);
                RenderersBounds(lightmapUsers[k], out centers[e], out extents[e]);
            }
            start[n] = mats.Count;
            rendererStart[n] = lightmapRenderers.Count; // texture entries come first, with empty ranges

            Undo.RecordObject(stream, "Export Stream");
            var ctx = new ExportContext { stream = stream, exportDir = exportDir, baseUrl = baseUrl, backupUrl = backupUrl };
            foreach (IStreamExtension x in extensions) x.Export(ctx);
            pngBytes += ctx.bytes;
            var manifest = new System.Text.StringBuilder("{\"format\":" + Udon.StreamData.ManifestFormat);
            foreach (KeyValuePair<string, string> kv in ctx.manifest) manifest.Append(",\"").Append(kv.Key).Append("\":").Append(kv.Value);
            File.WriteAllText(Path.Combine(exportDir, ManifestFile), manifest.Append("}\n").ToString());
            stream.manifestUrl = new VRCUrl(baseUrl + ManifestFile);
            stream.manifestBackupUrl = new VRCUrl(backupUrl.Length > 0 ? backupUrl + ManifestFile : "");
            stream.entryUrls = urls;
            stream.entryBackupUrls = backups;
            stream.entryFallbacks = fallbacks;
            stream.entryTargetStart = start;
            stream.targetMaterials = mats.ToArray();
            stream.targetProperties = props.ToArray();
            stream.entryCenter = centers;
            stream.entryExtents = extents;
            stream.entryIsLightmap = isLightmap;
            stream.entryRendererStart = rendererStart;
            stream.targetRenderers = lightmapRenderers.ToArray();
            stream.lightmapDecodeMaterial = lightmaps.Count > 0 ? DecodeMaterial() : null;
            stream.entryPage = pages;
            stream.entryRect = rects;
            stream.atlasCropMaterial = atlasPages > 0 ? CropMaterial() : null;
            PrefabUtility.RecordPrefabInstancePropertyModifications(stream);
            EditorUtility.SetDirty(stream);
            AssetDatabase.SaveAssets();
            return textures.Count + " texture(s) (" + atlasPages + " atlas page(s)) and " + lightmaps.Count + " lightmap(s)" + ctx.note + " exported to " + exportDir + " (" + (pngBytes / 1024) + " KB to host, "
                + (fallbackBytes / 1024) + " KB of fallbacks in the world).";
        }

        /// <summary>
        /// Swaps every streamed material in the scene for a copy holding the fallback textures, so the full-size
        /// originals stay out of the build and Play mode shows what players see before downloads finish.
        /// Returns the original → copy map.
        /// </summary>
        public static Dictionary<Material, Material> ApplyFallbacks(Scene scene)
        {
            var map = new Dictionary<Material, Material>();
            var streams = new List<Udon.StreamData>();
            foreach (GameObject root in scene.GetRootGameObjects())
                streams.AddRange(root.GetComponentsInChildren<Udon.StreamData>(true));
            if (streams.Count == 0) return map;

            foreach (Udon.StreamData s in streams)
            {
                if (s.entryTargetStart == null) continue;
                for (int e = 0; e + 1 < s.entryTargetStart.Length; e++)
                {
                    Texture2D fallback = s.entryFallbacks[e];
                    if (fallback == null)
                    {
                        Debug.LogWarning("[StreamData] Missing fallback for stream entry " + e + "; run Export Stream again.", s);
                        continue;
                    }
                    for (int t = s.entryTargetStart[e]; t < s.entryTargetStart[e + 1]; t++)
                    {
                        Material m = s.targetMaterials[t];
                        if (m == null) continue;
                        if (!map.TryGetValue(m, out Material copy))
                        {
                            copy = new Material(m) { name = m.name + " (stream fallback)" };
                            map[m] = copy;
                        }
                        copy.SetTexture(s.targetProperties[t], fallback);
                    }
                }
            }

            foreach (Renderer r in SceneRenderers(scene))
            {
                Material[] mats = r.sharedMaterials;
                if (Swap(mats, map)) r.sharedMaterials = mats;
            }
            foreach (IStreamExtension x in Extensions()) x.ApplyFallbacks(scene, map);
            SwapDynamicMaterials(scene, map);
            foreach (Udon.StreamData s in streams)
            {
                Swap(s.targetMaterials, map);
                s.streamMaterials = null; // would pull the full-size originals into the build
                Sync(s);
            }
            return map;
        }

        public static string Md5(byte[] data)
        {
            using (var md5 = System.Security.Cryptography.MD5.Create())
                return System.BitConverter.ToString(md5.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>Colour lightmaps of the stream's scene that some renderer uses, with those renderers.</summary>
        private static void FindLightmaps(Udon.StreamData stream, Renderer[] renderers, List<Texture2D> lightmaps, List<List<Renderer>> users)
        {
            if (SceneManager.GetActiveScene() != stream.gameObject.scene)
                Debug.LogWarning("[StreamData] Lightmaps are read from the active scene; make the stream's scene active.", stream);
            LightmapData[] data = LightmapSettings.lightmaps;
            for (int i = 0; i < data.Length; i++)
            {
                if (data[i].lightmapColor == null) continue;
                var list = new List<Renderer>();
                foreach (Renderer r in renderers)
                    if (r is MeshRenderer && r.lightmapIndex == i) list.Add(r);
                if (list.Count == 0) continue;
                lightmaps.Add(data[i].lightmapColor);
                users.Add(list);
            }
        }

        /// <summary>
        /// The lightmap at full bake resolution (≤ <see cref="MaxSize"/>) as linear HDR. The import is switched to
        /// uncompressed full size while reading, then restored, so the shipped size never limits the stream.
        /// </summary>
        public static Texture2D ReadLightmapHdr(string path)
        {
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            int oldMax = importer.maxTextureSize;
            TextureImporterCompression oldCompression = importer.textureCompression;
            importer.GetSourceTextureWidthAndHeight(out int w, out int h);
            int full = Mathf.Clamp(Mathf.NextPowerOfTwo(Mathf.Max(w, h)), 32, 16384);
            bool changed = oldMax < full || oldCompression != TextureImporterCompression.Uncompressed;
            if (changed)
            {
                importer.maxTextureSize = full;
                importer.textureCompression = TextureImporterCompression.Uncompressed;
                importer.SaveAndReimport();
            }
            try
            {
                var src = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                float k = Mathf.Min(1f, (float)MaxSize / Mathf.Max(src.width, src.height));
                int tw = Mathf.Max(1, Mathf.RoundToInt(src.width * k));
                int th = Mathf.Max(1, Mathf.RoundToInt(src.height * k));
                var rt = RenderTexture.GetTemporary(tw, th, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
                Graphics.Blit(src, rt);
                var prev = RenderTexture.active;
                RenderTexture.active = rt;
                var dst = new Texture2D(tw, th, TextureFormat.RGBAFloat, false, true);
                dst.ReadPixels(new Rect(0, 0, tw, th), 0, 0);
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);
                bool hdr = src.format == TextureFormat.RGBAHalf || src.format == TextureFormat.RGBAFloat
                    || src.format == TextureFormat.BC6H || src.format == TextureFormat.RGB9e5Float;
                if (!hdr)
                {
                    // 8-bit import = Unity's RGBM (Normal Quality encoding, linear colour space): rgb * 34.49 * a^2.2.
                    Color[] px = dst.GetPixels();
                    for (int i = 0; i < px.Length; i++)
                    {
                        float m = 34.49f * Mathf.Pow(px[i].a, 2.2f);
                        px[i] = new Color(px[i].r * m, px[i].g * m, px[i].b * m, 1f);
                    }
                    dst.SetPixels(px);
                }
                dst.Apply(false);
                return dst;
            }
            finally
            {
                if (changed)
                {
                    importer.maxTextureSize = oldMax;
                    importer.textureCompression = oldCompression;
                    importer.SaveAndReimport();
                }
            }
        }

        /// <summary>
        /// Packs linear HDR into 8 bits: a = brightness / <see cref="RgbmRange"/> (rounded up), rgb = colour / (a × range),
        /// gamma-encoded for precision in the darks. Inverse: <see cref="DecodeRgbm"/> and LightmapDecode.shader.
        /// </summary>
        public static Color32 EncodeRgbm(Color hdr)
        {
            float m = Mathf.Max(hdr.r, Mathf.Max(hdr.g, Mathf.Max(hdr.b, 1e-6f))) / RgbmRange;
            byte a = (byte)Mathf.Clamp(Mathf.CeilToInt(m * 255f), 1, 255);
            float scale = 1f / (a / 255f * RgbmRange);
            return new Color32(Gamma8(hdr.r * scale), Gamma8(hdr.g * scale), Gamma8(hdr.b * scale), a);
        }

        public static Color DecodeRgbm(Color32 c)
        {
            float m = c.a / 255f * RgbmRange;
            return new Color(Mathf.GammaToLinearSpace(c.r / 255f) * m, Mathf.GammaToLinearSpace(c.g / 255f) * m,
                Mathf.GammaToLinearSpace(c.b / 255f) * m, 1f);
        }

        private static byte Gamma8(float linear) => (byte)Mathf.RoundToInt(Mathf.LinearToGammaSpace(Mathf.Clamp01(linear)) * 255f);

        private static Texture2D EncodeRgbmTexture(Texture2D hdr)
        {
            Color[] src = hdr.GetPixels();
            var px = new Color32[src.Length];
            for (int i = 0; i < src.Length; i++) px[i] = EncodeRgbm(src[i]);
            var tex = new Texture2D(hdr.width, hdr.height, TextureFormat.RGBA32, false, true);
            tex.SetPixels32(px);
            tex.Apply(false);
            return tex;
        }

        public static List<IStreamExtension> Extensions()
        {
            var list = new List<IStreamExtension>();
            foreach (System.Type t in TypeCache.GetTypesDerivedFrom<IStreamExtension>())
                if (!t.IsAbstract && !t.IsInterface) list.Add((IStreamExtension)System.Activator.CreateInstance(t));
            return list;
        }

        private static Material DecodeMaterial()
        {
            var mat = AssetDatabase.LoadAssetAtPath<Material>(DecodeMaterialPath);
            if (mat == null)
            {
                mat = new Material(Shader.Find("Hidden/StreamData/LightmapDecode"));
                AssetDatabase.CreateAsset(mat, DecodeMaterialPath);
            }
            mat.SetFloat("_Range", RgbmRange);
            mat.SetFloat("_SourceLinear", DownloadsAreLinear ? 1f : 0f);
            EditorUtility.SetDirty(mat);
            return mat;
        }

        private static Material CropMaterial()
        {
            var mat = AssetDatabase.LoadAssetAtPath<Material>(CropMaterialPath);
            if (mat != null) return mat;
            mat = new Material(Shader.Find("Hidden/StreamData/AtlasCrop"));
            AssetDatabase.CreateAsset(mat, CropMaterialPath);
            return mat;
        }

        /// <summary>
        /// Shelf-packs <paramref name="sizes"/> (tallest first) into pages of at most <paramref name="side"/> squared.
        /// Returns the page count; per item its page and pixel rect, per page its used size.
        /// </summary>
        public static int PackPages(Vector2Int[] sizes, int side, out int[] page, out RectInt[] rects, out Vector2Int[] pageSizes)
        {
            int n = sizes.Length;
            var order = new List<int>();
            for (int i = 0; i < n; i++) order.Add(i);
            order.Sort((a, b) => sizes[a].y != sizes[b].y ? sizes[b].y.CompareTo(sizes[a].y) : sizes[b].x.CompareTo(sizes[a].x));
            page = new int[n];
            rects = new RectInt[n];
            var used = new List<Vector2Int>();
            int x = 0, y = 0, shelf = 0;
            foreach (int i in order)
            {
                Vector2Int s = sizes[i];
                if (used.Count > 0 && x + s.x > side)
                {
                    y += shelf;
                    x = shelf = 0;
                }
                if (used.Count == 0 || y + s.y > side)
                {
                    used.Add(Vector2Int.zero);
                    x = y = shelf = 0;
                }
                int p = used.Count - 1;
                page[i] = p;
                rects[i] = new RectInt(x, y, s.x, s.y);
                x += s.x;
                shelf = Mathf.Max(shelf, s.y);
                used[p] = Vector2Int.Max(used[p], new Vector2Int(x, y + s.y));
            }
            pageSizes = used.ToArray();
            return used.Count;
        }

        private static void RenderersBounds(List<Renderer> list, out Vector3 center, out Vector3 extents)
        {
            Bounds b = list[0].bounds;
            for (int i = 1; i < list.Count; i++) b.Encapsulate(list[i].bounds);
            center = b.center;
            extents = b.extents;
        }

        public const int LocalTestPort = 8765;

        /// <summary>
        /// Play mode: points the scene's streams at its Export~ on disk instead of the host, so editor tests need no
        /// publish (builds keep the host URLs). Served by the localhost test server: VRChat's string downloader refuses
        /// file:/// URLs ("Strings may only be downloaded from HTTP(S) URLs"). Backups are cleared: there is only the
        /// local copy.
        /// Skips streams already baked to localhost and scenes with nothing exported.
        /// </summary>
        public static void UseLocal(Scene scene)
        {
            string dir = ExportDir(scene.path);
            if (string.IsNullOrEmpty(scene.path) || !File.Exists(Path.Combine(dir, ManifestFile))) return;
            foreach (GameObject root in scene.GetRootGameObjects())
            foreach (Udon.StreamData s in root.GetComponentsInChildren<Udon.StreamData>(true))
            {
                string baked = s.manifestUrl == null ? "" : s.manifestUrl.Get();
                if (!baked.EndsWith(ManifestFile) || StreamTestServer.LocalPort(baked) != 0) continue;
                string host = baked.Substring(0, baked.Length - ManifestFile.Length);
                if (!StreamTestServer.Running || StreamTestServer.Dir != dir)
                    StreamTestServer.Start(dir, StreamTestServer.Running ? StreamTestServer.Port : LocalTestPort);
                string local = "http://localhost:" + StreamTestServer.Port + "/";
                VRCUrl Local(VRCUrl u)
                {
                    string url = u == null ? "" : u.Get();
                    return url.StartsWith(host) ? new VRCUrl(local + url.Substring(host.Length)) : u;
                }
                // Every VRCUrl field, subclass ones too: backups cleared (one local host), the rest pointed at it.
                foreach (System.Reflection.FieldInfo f in s.GetType().GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                {
                    bool backup = f.Name.Contains("Backup");
                    if (f.FieldType == typeof(VRCUrl))
                        f.SetValue(s, backup ? new VRCUrl("") : Local((VRCUrl)f.GetValue(s)));
                    else if (f.FieldType == typeof(VRCUrl[]) && f.GetValue(s) is VRCUrl[] urls)
                        for (int i = 0; i < urls.Length; i++) urls[i] = backup ? new VRCUrl("") : Local(urls[i]);
                }
                Sync(s);
                Debug.Log("[StreamData] Play mode streams " + scene.name + " from Export~ at " + local + " (VRChat builds use " + host
                    + "). Tools > StreamData > Publish > Play Mode Uses Export~ to change.", s);
            }
        }

        /// <summary>Copies proxy fields to the backing UdonBehaviour (absent on bare components, e.g. in tests).</summary>
        public static void Sync(UdonSharpBehaviour b)
        {
            VRC.Udon.UdonBehaviour backing = UdonSharpEditorUtility.GetBackingUdonBehaviour(b);
            if (backing != null && backing.programSource != null) UdonSharpEditorUtility.CopyProxyToUdon(b);
        }

        public static bool Swap(Material[] mats, Dictionary<Material, Material> map)
        {
            if (mats == null) return false;
            bool changed = false;
            for (int i = 0; i < mats.Length; i++)
                if (mats[i] != null && map.TryGetValue(mats[i], out Material copy))
                {
                    mats[i] = copy;
                    changed = true;
                }
            return changed;
        }

        /// <summary>
        /// The scene descriptor's Dynamic Materials (filled by the VRChat SDK with every scene material) would pull the
        /// originals, and all their textures, into the build next to the swapped copies.
        /// </summary>
        public static void SwapDynamicMaterials(Scene scene, Dictionary<Material, Material> map)
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            foreach (VRC_SceneDescriptor d in root.GetComponentsInChildren<VRC_SceneDescriptor>(true))
            {
                if (d.DynamicMaterials == null) continue;
                for (int i = 0; i < d.DynamicMaterials.Count; i++)
                    if (d.DynamicMaterials[i] != null && map.TryGetValue(d.DynamicMaterials[i], out Material copy))
                        d.DynamicMaterials[i] = copy;
            }
        }

        private static Renderer[] SceneRenderers(Scene scene)
        {
            var list = new List<Renderer>();
            foreach (GameObject root in scene.GetRootGameObjects()) list.AddRange(root.GetComponentsInChildren<Renderer>(true));
            return list.ToArray();
        }

        private static void UsersBounds(Renderer[] renderers, HashSet<Material> users, Vector3 fallbackCenter, out Vector3 center, out Vector3 extents)
        {
            bool any = false;
            var b = new Bounds();
            foreach (Renderer r in renderers)
            {
                bool uses = false;
                foreach (Material m in r.sharedMaterials) uses |= m != null && users.Contains(m);
                if (!uses) continue;
                if (any) b.Encapsulate(r.bounds);
                else b = r.bounds;
                any = true;
            }
            // Unused in the scene (e.g. set from Udon): treat as everywhere, so it loads first.
            center = any ? b.center : fallbackCenter;
            extents = any ? b.extents : Vector3.one * 100000f;
        }

        /// <summary>
        /// Host name of an image: page_ + content hash, so the host shows no asset names and a changed image never
        /// replaces the file an uploaded world reads.
        /// </summary>
        private static string PageFile(byte[] png) => "page_" + Md5(png).Substring(0, 8);

        /// <summary>The texture at full source quality (PNG/JPG read from disk), shrunk to <paramref name="maxSize"/>.</summary>
        private static Texture2D LoadSource(string path, Texture2D imported, int maxSize)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            Texture2D src;
            if (ext == ".png" || ext == ".jpg" || ext == ".jpeg")
            {
                src = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                src.LoadImage(File.ReadAllBytes(path));
            }
            else src = Resize(imported, Mathf.Max(imported.width, imported.height), false);
            if (Mathf.Max(src.width, src.height) <= maxSize) return src;
            Texture2D shrunk = Resize(src, maxSize, false);
            Object.DestroyImmediate(src);
            return shrunk;
        }

        /// <summary>GPU-resamples <paramref name="src"/> so its longest side is <paramref name="size"/> (sRGB kept).</summary>
        private static Texture2D Resize(Texture src, int size, bool mips)
        {
            float k = (float)size / Mathf.Max(src.width, src.height);
            int w = Mathf.Max(1, Mathf.RoundToInt(src.width * k));
            int h = Mathf.Max(1, Mathf.RoundToInt(src.height * k));
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            Graphics.Blit(src, rt);
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            var dst = new Texture2D(w, h, TextureFormat.RGBA32, mips, false);
            dst.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            dst.Apply(mips);
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);
            return dst;
        }

        private static string Sanitize(string name)
        {
            var sb = new System.Text.StringBuilder();
            foreach (char c in name) sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            return sb.ToString();
        }
    }

    /// <summary>
    /// Adds data of its own to Export Stream and builds (found by type, needs a public parameterless constructor).
    /// OpenWorld uses it for its Block layout.
    /// </summary>
    public interface IStreamExtension
    {
        /// <summary>True when the material texture property isn't worth streaming (e.g. the build strips it).</summary>
        bool SkipSlot(Udon.StreamData stream, string property);

        /// <summary>Writes extra files to ctx.exportDir and bakes their URLs; adds manifest members and bytes.</summary>
        void Export(ExportContext ctx);

        /// <summary>Builds and Play mode, after the fallback copies exist (original → copy in map).</summary>
        void ApplyFallbacks(Scene scene, Dictionary<Material, Material> map);
    }

    public sealed class ExportContext
    {
        public Udon.StreamData stream;
        public string exportDir, baseUrl, backupUrl;
        /// <summary>Extra manifest members: name → raw JSON value.</summary>
        public readonly Dictionary<string, string> manifest = new Dictionary<string, string>();
        public long bytes;
        /// <summary>Appended to the export summary, e.g. ", Block placement 12 KB".</summary>
        public string note = "";
    }

    /// <summary>Ships fallbacks instead of the full-size streamed textures (builds and Play mode).</summary>
    internal sealed class StreamSceneProcessor : IProcessSceneWithReport
    {
        public int callbackOrder => -1500;

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            StreamExporter.ApplyFallbacks(scene);
            if (Application.isPlaying && PublishSettings.instance.playModeLocal) StreamExporter.UseLocal(scene);
        }
    }

    [CustomEditor(typeof(Udon.StreamData), true)]
    internal sealed class StreamDataEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            if (UdonSharpGUI.DrawDefaultUdonSharpBehaviourHeader(target)) return;
            var stream = (Udon.StreamData)target;
            if (GUILayout.Button(new GUIContent("Export Stream",
                    "Writes the full-size textures to <scene>_StreamData/Export~ (upload that folder to Base Url) and makes the fallbacks that ship in the world. Run again after changing textures, materials or URLs.")))
            {
                try { Debug.Log("[StreamData] " + StreamExporter.Export(stream), stream); }
                catch (System.Exception e) { Debug.LogError("[StreamData] Export Stream failed: " + e.Message, stream); }
            }
            StreamTestServer.DrawButton(stream);
            if (GUILayout.Button(new GUIContent("Package for Host",
                    "Zips Export~ with files.txt, .nojekyll and _headers into <scene>_StreamData/Package~, ready to upload to Base Url. Needs the real (non-localhost) Base Url baked by Export Stream.")))
            {
                try { Debug.Log("[StreamData] Packaged for host: " + StreamPackager.Package(stream), stream); }
                catch (System.Exception e) { Debug.LogError("[StreamData] Package for Host failed: " + e.Message, stream); }
            }
            int n = stream.entryUrls == null ? 0 : stream.entryUrls.Length;
            EditorGUILayout.HelpBox(n + " streamed texture(s) baked.", MessageType.None);
            DrawDefaultInspector();
        }
    }
}
