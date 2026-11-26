using UdonSharp;
using UnityEngine;
using VRC.SDK3.Data;
using VRC.SDK3.Image;
using VRC.SDK3.Rendering;
using VRC.SDK3.StringLoading;
using VRC.SDKBase;
using VRC.Udon.Common.Interfaces;

namespace LogicCuteGuy.StreamData.Udon
{
    /// <summary>
    /// Streams full-resolution textures from the web after the world loads.
    /// Export Stream (editor) writes every colour texture of <see cref="streamMaterials"/> as a PNG (no file extension) into
    /// "&lt;scene&gt;_StreamData/Export~" (push that folder to the host) and makes a small fallback copy of each.
    /// Small textures are packed into atlas pages (page_*, ≤ 2048²; every host file is named by content hash): a page downloads as one image and each of its
    /// textures is copied out into its own RenderTexture (one Blit), then the page is destroyed.
    /// Builds and Play mode ship the fallbacks only (materials are swapped for copies by the scene processor), so the
    /// world works offline and its download stays small. At runtime images download one at a time, nearest to the
    /// player first (VRChat allows one image per 5 s), and replace their fallbacks. With a load distance, textures
    /// far away go back to their fallback and free their memory.
    /// With Stream Lightmaps, the scene's colour lightmaps are exported as RGBM PNGs too; a download is decoded by
    /// one Blit into a RenderTexture and set as unity_Lightmap on its renderers' property blocks.
    /// Export also writes manifest (format + whatever extensions add). It downloads first: when it fails (offline,
    /// blocked URL) no image is requested at all.
    /// Subclasses stream data of their own through the virtual _On*/_Step* hooks (e.g. OpenWorld's Block layout).
    /// Fields under "Baked" are written by Export Stream; do not edit by hand.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class StreamData : UdonSharpBehaviour
    {
        public const byte StateFallback = 0;
        public const byte StateLoading = 1;
        public const byte StateLoaded = 2;
        public const byte StateFailed = 3;

        [Header("Hosts")]
        [Tooltip("URL of the folder holding the exported images, ending in /. GitHub Pages (https://<user>.github.io/<repo>/) works for everyone; other hosts need players to allow untrusted URLs.")]
        public string baseUrl;
        [Tooltip("Optional second host, tried when an image fails on the first.")]
        public string backupBaseUrl;

        [Header("Content")]
        [Tooltip("Materials whose colour (sRGB, Default type) textures stream. Builds ship them with small fallback copies.")]
        public Material[] streamMaterials;
        [Tooltip("Longest side of the fallback textures that ship in the world.")]
        public int fallbackSize = 128;
        [Tooltip("Longest side of the streamed textures (≤ 2048, VRChat's image limit). 1024 packs 4 per atlas page and takes a quarter of the memory of 2048.")]
        public int maxStreamSize = 1024;
        [Tooltip("Also stream the scene's colour lightmaps (full resolution from the bake). The world ships the imported lightmaps, so lower their size with Lightmap Ship Size.")]
        public bool streamLightmaps;
        [Tooltip("When > 0, Export Stream sets the Max Size of the scene's lightmap textures to this, so only small lightmaps ship. 0 = leave the import settings alone.")]
        public int lightmapShipSize = 0;

        [Header("Loading")]
        [Tooltip("Optional. Measures distance from this transform instead of the local player (testing, cameras).")]
        public Transform target;
        [Tooltip("Metres from the player to a texture's users within which it downloads. 0 = everything (nearest first), never unloaded.")]
        public float loadDistance = 0f;
        [Tooltip("Downloaded textures farther than Load Distance x this go back to their fallback and free their memory.")]
        public float unloadFactor = 1.5f;
        [Tooltip("Seconds between distance checks.")]
        public float checkInterval = 1f;

        [Header("Baked")]
        // One entry per streamed texture. Its targets (material + texture property) are
        // targetMaterials/targetProperties[entryTargetStart[e] .. entryTargetStart[e + 1]).
        [HideInInspector] public VRCUrl[] entryUrls;
        [HideInInspector] public VRCUrl[] entryBackupUrls;
        [HideInInspector] public Texture2D[] entryFallbacks;
        [HideInInspector] public int[] entryTargetStart;
        [HideInInspector] public Material[] targetMaterials;
        [HideInInspector] public string[] targetProperties;
        // World bounds of everything using the entry's materials, for distance ordering.
        [HideInInspector] public Vector3[] entryCenter;
        [HideInInspector] public Vector3[] entryExtents;
        // Lightmap entries: the renderers using that lightmap are
        // targetRenderers[entryRendererStart[e] .. entryRendererStart[e + 1]); their fallback is the shipped lightmap.
        [HideInInspector] public bool[] entryIsLightmap;
        [HideInInspector] public int[] entryRendererStart;
        [HideInInspector] public Renderer[] targetRenderers;
        [HideInInspector] public Material lightmapDecodeMaterial;
        // Atlas entries: entryPage >= 0 (entries of a page share its URL), entryRect = place in the page in uv.
        [HideInInspector] public int[] entryPage;
        [HideInInspector] public Vector4[] entryRect;
        [HideInInspector] public Material atlasCropMaterial;
        [HideInInspector] public VRCUrl manifestUrl;
        [HideInInspector] public VRCUrl manifestBackupUrl;

        public const int ManifestFormat = 1;
        public const byte ManifestPending = 0;
        public const byte ManifestOk = 1;
        public const byte ManifestFailed = 2;

        [System.NonSerialized] public byte[] state;
        private Texture2D[] _loaded;
        private RenderTexture[] _decoded;
        private MaterialPropertyBlock _block;
        private Bounds[] _bounds;
        protected VRCImageDownloader _downloader;
        private TextureInfo _info;
        private TextureInfo _pageInfo;
        // Image downloading: entry, -1 = none, below -1 = a subclass download (see _OnImage).
        protected int _pending = -1;
        protected bool _pendingBackup;
        private float _nextCheck;
        [System.NonSerialized] public byte manifestState;
        private bool _manifestBackup;

        private void Start()
        {
            _downloader = new VRCImageDownloader();
            _Init();
            if (IsSet(manifestUrl)) VRCStringDownloader.LoadUrl(manifestUrl, (IUdonEventReceiver)this);
            else manifestState = ManifestOk; // exported before manifests existed
        }

        protected static bool IsSet(VRCUrl url)
        {
            return url != null && !string.IsNullOrEmpty(url.Get());
        }

        public override void OnStringLoadSuccess(IVRCStringDownload result)
        {
            if (manifestState == ManifestPending) _ReadManifest(result.Result);
            else _OnStringLoaded(result);
        }

        public override void OnStringLoadError(IVRCStringDownload result)
        {
            if (manifestState != ManifestPending)
            {
                _OnStringError(result);
                return;
            }
            if (!_manifestBackup && IsSet(manifestBackupUrl))
            {
                _manifestBackup = true;
                VRCStringDownloader.LoadUrl(manifestBackupUrl, (IUdonEventReceiver)this);
                return;
            }
            Debug.LogWarning("[StreamData] Stream host unreachable, keeping the shipped content: " + result.Url + " (" + result.Error + ")");
            _FailAll();
        }

        /// <summary>Applies a downloaded manifest. Public for tests.</summary>
        public void _ReadManifest(string json)
        {
            if (!VRCJson.TryDeserializeFromJson(json, out DataToken root) || root.TokenType != TokenType.DataDictionary
                || !root.DataDictionary.TryGetValue("format", TokenType.Double, out DataToken format)
                || (int)format.Double != ManifestFormat)
            {
                Debug.LogWarning("[StreamData] Unknown stream manifest; keeping the shipped content.");
                _FailAll();
                return;
            }
            manifestState = ManifestOk;
            _OnManifest(root.DataDictionary);
        }

        // Hooks for subclasses streaming data of their own.

        /// <summary>Called by _Init after the texture state is reset.</summary>
        protected virtual void _OnInit() { }

        /// <summary>The manifest was read (format ok).</summary>
        protected virtual void _OnManifest(DataDictionary manifest) { }

        /// <summary>A string download that isn't the manifest finished.</summary>
        protected virtual void _OnStringLoaded(IVRCStringDownload result) { }

        protected virtual void _OnStringError(IVRCStringDownload result) { }

        /// <summary>Each check after the manifest: start string downloads here (they have their own queue).</summary>
        protected virtual void _StepData(Vector3 pos) { }

        /// <summary>
        /// Each check while no image downloads, before textures: start one with _downloader, set _pending to a value
        /// below -1 and return true.
        /// </summary>
        protected virtual bool _StepImage(Vector3 pos) { return false; }

        /// <summary>The subclass image <paramref name="pending"/> (below -1) arrived; reset _pending when done with it.</summary>
        protected virtual void _OnImage(int pending, IVRCImageDownload result) { _pending = -1; }

        protected virtual void _OnImageError(int pending, IVRCImageDownload result) { _pending = -1; }

        private void _FailAll()
        {
            manifestState = ManifestFailed;
            for (int e = 0; e < state.Length; e++)
                if (state[e] == StateFallback) state[e] = StateFailed;
        }

        private void OnDestroy()
        {
            if (_downloader != null) _downloader.Dispose();
        }

        /// <summary>Resets every entry to its fallback. Called by Start; public for tests.</summary>
        public void _Init()
        {
            int n = entryUrls == null ? 0 : entryUrls.Length;
            state = new byte[n];
            _loaded = new Texture2D[n];
            _decoded = new RenderTexture[n];
            _block = new MaterialPropertyBlock();
            _bounds = new Bounds[n];
            for (int e = 0; e < n; e++) _bounds[e] = new Bounds(entryCenter[e], entryExtents[e] * 2f);
            _pending = -1;
            _info = new TextureInfo();
            _info.GenerateMipMaps = true;
            _info.AnisoLevel = 4;
            _pageInfo = new TextureInfo();
            _pageInfo.GenerateMipMaps = false;
            _pageInfo.FilterMode = FilterMode.Point;
            manifestState = ManifestPending;
            _OnInit();
        }

        private void Update()
        {
            if (Time.time < _nextCheck) return;
            _nextCheck = Time.time + checkInterval;
            _Step(TargetPosition());
        }

        /// <summary>
        /// Runs <see cref="_Pick"/>, the subclass steps, and starts the next image if none is downloading: a subclass
        /// one (see _StepImage), else the nearest texture. Returns the texture entry started, or -1.
        /// </summary>
        public int _Step(Vector3 pos)
        {
            int best = _Pick(pos);
            if (manifestState != ManifestOk) return -1;
            _StepData(pos);
            if (_pending != -1) return -1;
            if (_StepImage(pos)) return -1;
            if (best < 0) return -1;
            _pending = best;
            _pendingBackup = false;
            state[best] = StateLoading;
            int page = Page(best);
            if (page >= 0)
                for (int e = 0; e < state.Length; e++)
                    if (state[e] == StateFallback && Page(e) == page) state[e] = StateLoading;
            _downloader.DownloadImage(entryUrls[best], null, (IUdonEventReceiver)this, page >= 0 ? _pageInfo : _info);
            return best;
        }

        /// <summary>Unloads entries that are too far and returns the nearest one still waiting to download, or -1.</summary>
        public int _Pick(Vector3 pos)
        {
            if (state == null) return -1;
            float unloadSq = loadDistance * unloadFactor;
            unloadSq *= unloadSq;
            float loadSq = loadDistance * loadDistance;
            int best = -1;
            float bestSq = float.MaxValue;
            for (int e = 0; e < state.Length; e++)
            {
                float sq = _bounds[e].SqrDistance(pos);
                if (state[e] == StateLoaded)
                {
                    if (loadDistance > 0f && sq > unloadSq) _Unload(e);
                    continue;
                }
                if (state[e] != StateFallback || (loadDistance > 0f && sq > loadSq) || sq >= bestSq) continue;
                best = e;
                bestSq = sq;
            }
            return best;
        }

        public override void OnImageLoadSuccess(IVRCImageDownload result)
        {
            int e = _pending;
            if (e < -1)
            {
                _OnImage(e, result);
                return;
            }
            _pending = -1;
            if (e < 0) return;
            if (IsLightmap(e)) _ApplyLightmap(e, result.Result);
            else if (Page(e) >= 0) _ApplyPage(e, result.Result);
            else _Apply(e, result.Result);
        }

        public override void OnImageLoadError(IVRCImageDownload result)
        {
            int e = _pending;
            if (e < -1)
            {
                _OnImageError(e, result);
                return;
            }
            if (e < 0) return;
            if (!_pendingBackup && entryBackupUrls != null && entryBackupUrls.Length > e && IsSet(entryBackupUrls[e]))
            {
                _pendingBackup = true;
                _downloader.DownloadImage(entryBackupUrls[e], null, (IUdonEventReceiver)this, Page(e) >= 0 ? _pageInfo : _info);
                return;
            }
            Debug.LogWarning("[StreamData] Stream failed, keeping the fallback: " + result.Url + " (" + result.Error + ")");
            _pending = -1;
            state[e] = StateFailed;
            int page = Page(e);
            if (page >= 0)
                for (int k = 0; k < state.Length; k++)
                    if (state[k] == StateLoading && Page(k) == page) state[k] = StateFailed;
        }

        /// <summary>Puts a downloaded texture on the entry's targets. Public for tests.</summary>
        public void _Apply(int e, Texture2D tex)
        {
            _loaded[e] = tex;
            state[e] = StateLoaded;
            SetTargets(e, tex);
        }

        /// <summary>
        /// Copies every waiting texture of <paramref name="e"/>'s atlas page into its own RenderTexture (mipmapped,
        /// wrap and filter of its fallback) and destroys the page. Public for tests.
        /// </summary>
        public void _ApplyPage(int e, Texture2D page)
        {
            int p = Page(e);
            for (int k = 0; k < state.Length; k++)
            {
                if (Page(k) != p || (k != e && state[k] != StateLoading)) continue;
                Vector4 r = entryRect[k];
                var rt = new RenderTexture(Mathf.RoundToInt(r.z * page.width), Mathf.RoundToInt(r.w * page.height), 0,
                    RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                rt.useMipMap = true;
                rt.autoGenerateMips = true;
                rt.anisoLevel = 4;
                Texture2D fallback = entryFallbacks[k];
                if (fallback != null)
                {
                    rt.wrapMode = fallback.wrapMode;
                    rt.filterMode = fallback.filterMode;
                }
                rt.Create();
                atlasCropMaterial.SetVector("_Rect", r);
                VRCGraphics.Blit(page, rt, atlasCropMaterial);
                _decoded[k] = rt;
                state[k] = StateLoaded;
                SetTargets(k, rt);
            }
            Destroy(page);
        }

        /// <summary>
        /// Decodes a downloaded RGBM lightmap into a linear RenderTexture in the encoding the platform's shaders expect
        /// and gives it to the entry's renderers as unity_Lightmap (per-renderer property block; Udon can't touch
        /// LightmapSettings). The download itself is destroyed right away.
        /// </summary>
        public void _ApplyLightmap(int e, Texture2D tex)
        {
#if UNITY_ANDROID || UNITY_IOS
            RenderTextureFormat format = RenderTextureFormat.ARGB32; // ponytail: assumes RGBM/dLDR lightmap encoding on mobile
#else
            RenderTextureFormat format = RenderTextureFormat.ARGBHalf;
#endif
            var rt = new RenderTexture(tex.width, tex.height, 0, format, RenderTextureReadWrite.Linear);
            rt.useMipMap = true;
            rt.autoGenerateMips = true;
            rt.wrapMode = TextureWrapMode.Clamp;
            rt.Create();
            VRCGraphics.Blit(tex, rt, lightmapDecodeMaterial);
            Destroy(tex);
            _decoded[e] = rt;
            state[e] = StateLoaded;
            SetRenderers(e, rt);
        }

        /// <summary>Puts the fallback back and destroys the downloaded texture (it would stay in memory otherwise).</summary>
        public void _Unload(int e)
        {
            if (IsLightmap(e)) SetRenderers(e, entryFallbacks[e]);
            else SetTargets(e, entryFallbacks[e]);
            if (_decoded[e] != null)
            {
                _decoded[e].Release();
                Destroy(_decoded[e]);
            }
            _decoded[e] = null;
            if (_loaded[e] != null) Destroy(_loaded[e]);
            _loaded[e] = null;
            state[e] = StateFallback;
        }

        /// <summary>The entry's atlas page, or -1 when it downloads as its own image.</summary>
        private int Page(int e)
        {
            return entryPage != null && entryPage.Length > e ? entryPage[e] : -1;
        }

        private bool IsLightmap(int e)
        {
            return entryIsLightmap != null && entryIsLightmap.Length > e && entryIsLightmap[e];
        }

        private void SetRenderers(int e, Texture tex)
        {
            for (int r = entryRendererStart[e]; r < entryRendererStart[e + 1]; r++)
            {
                Renderer target = targetRenderers[r];
                if (target == null) continue;
                target.GetPropertyBlock(_block);
                _block.SetTexture("unity_Lightmap", tex);
                target.SetPropertyBlock(_block);
            }
        }

        private void SetTargets(int e, Texture tex)
        {
            for (int t = entryTargetStart[e]; t < entryTargetStart[e + 1]; t++)
                if (targetMaterials[t] != null) targetMaterials[t].SetTexture(targetProperties[t], tex);
        }

        private Vector3 TargetPosition()
        {
            if (target != null) return target.position;
            VRCPlayerApi player = Networking.LocalPlayer;
            return Utilities.IsValid(player) ? player.GetPosition() : transform.position;
        }
    }
}
