using System.IO;
using LogicCuteGuy.StreamData.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using VRC.SDKBase;

namespace LogicCuteGuy.StreamData.Tests
{
    public class StreamTests
    {
        private const string Dir = "Assets/StreamDataTestTmp";
        private const string ScenePath = Dir + "/StreamScene.unity";
        private Scene _scene;

        [TearDown]
        public void TearDown()
        {
            // The test runner restores the user's scenes afterwards; leave the saved test scene before deleting it.
            if (_scene.IsValid()) EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Dir);
        }

        private static Texture2D MakeTexture(string name, int size, bool normalMap)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var px = new Color32[size * size];
            for (int i = 0; i < px.Length; i++) px[i] = new Color32((byte)(i % size), (byte)(i / size), 200, 255);
            tex.SetPixels32(px);
            string path = Dir + "/" + name + ".png";
            File.WriteAllBytes(path, tex.EncodeToPNG());
            Object.DestroyImmediate(tex);
            AssetDatabase.ImportAsset(path);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = normalMap ? TextureImporterType.NormalMap : TextureImporterType.Default;
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        [Test]
        public void Export_WritesPng_MakesFallback_AndBuildSwapsInFallbackCopies()
        {
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(Dir));
            Texture2D albedo = MakeTexture("Albedo", 256, false);
            Texture2D normal = MakeTexture("Normal", 256, true);
            var mat = new Material(Shader.Find("Standard"));
            mat.mainTexture = albedo;
            mat.SetTexture("_BumpMap", normal);
            AssetDatabase.CreateAsset(mat, Dir + "/Mat.mat");

            _scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.transform.position = new Vector3(50f, 0f, 20f);
            cube.GetComponent<Renderer>().sharedMaterial = mat;
            var stream = new GameObject("Stream").AddComponent<Udon.StreamData>();
            stream.baseUrl = "https://example.github.io/world/";
            stream.backupBaseUrl = "";
            stream.streamMaterials = new[] { mat };
            stream.fallbackSize = 32;
            EditorSceneManager.SaveScene(_scene, ScenePath);

            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("Not streamed.*_BumpMap"));
            StreamExporter.Export(stream);

            Assert.AreEqual(1, stream.entryUrls.Length, "the normal map is skipped");
            string file = Path.GetFileName(stream.entryUrls[0].Get());
            Assert.AreEqual("https://example.github.io/world/" + file, stream.entryUrls[0].Get());
            string png = Path.GetFullPath(Dir + "/StreamScene_StreamData/Export~/" + file);
            Assert.IsTrue(File.Exists(png), png);
            var check = new Texture2D(2, 2);
            check.LoadImage(File.ReadAllBytes(png));
            Assert.AreEqual(256, check.width, "full size on the host");
            Assert.AreEqual(new Color32(10, 3, 200, 255), check.GetPixels32()[3 * 256 + 10], "lossless copy of the source");
            Object.DestroyImmediate(check);
            Assert.AreEqual(32, stream.entryFallbacks[0].width);
            Assert.IsTrue(AssetDatabase.Contains(stream.entryFallbacks[0]));
            Assert.AreEqual(mat, stream.targetMaterials[0]);
            Assert.AreEqual("_MainTex", stream.targetProperties[0]);
            Assert.AreEqual(new Vector3(50f, 0f, 20f), stream.entryCenter[0]);

            var map = StreamExporter.ApplyFallbacks(_scene);
            Material copy = cube.GetComponent<Renderer>().sharedMaterial;
            Assert.AreNotEqual(mat, copy);
            Assert.AreEqual(copy, map[mat]);
            Assert.AreEqual(stream.entryFallbacks[0], copy.mainTexture);
            Assert.AreEqual(normal, copy.GetTexture("_BumpMap"), "non-streamed textures stay");
            Assert.AreEqual(albedo, mat.mainTexture, "the original asset is untouched");
            Assert.AreEqual(copy, stream.targetMaterials[0]);
            Assert.IsNull(stream.streamMaterials, "originals must not reach the build");
        }

        [Test]
        public void Export_PacksSmallTexturesIntoOnePage_AndApplyPageCropsEachBack()
        {
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(Dir));
            var a = new Material(Shader.Find("Standard")) { mainTexture = MakeTexture("A", 256, false) };
            var b = new Material(Shader.Find("Standard")) { mainTexture = MakeTexture("B", 128, false) };
            AssetDatabase.CreateAsset(a, Dir + "/A.mat");
            AssetDatabase.CreateAsset(b, Dir + "/B.mat");
            _scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var stream = new GameObject("Stream").AddComponent<Udon.StreamData>();
            stream.baseUrl = "https://example.github.io/world/";
            stream.backupBaseUrl = "";
            stream.streamMaterials = new[] { a, b };
            stream.fallbackSize = 32;
            EditorSceneManager.SaveScene(_scene, ScenePath);
            StreamExporter.Export(stream);

            Assert.AreEqual(stream.entryUrls[0].Get(), stream.entryUrls[1].Get(), "one download for both");
            StringAssert.Contains("/page_", stream.entryUrls[0].Get());
            Assert.AreEqual(0, stream.entryPage[0]);
            Assert.AreEqual(0, stream.entryPage[1]);
            Assert.IsNotNull(stream.atlasCropMaterial);
            string file = Path.GetFullPath(Dir + "/StreamScene_StreamData/Export~/" + Path.GetFileName(stream.entryUrls[0].Get()));
            var page = new Texture2D(2, 2, TextureFormat.RGBA32, false, false);
            page.LoadImage(File.ReadAllBytes(file));
            Assert.AreEqual(new Vector2Int(384, 256), new Vector2Int(page.width, page.height), "shelf: 256 then 128 beside it");

            stream._Init();
            stream.state[0] = stream.state[1] = Udon.StreamData.StateLoading;
            LogAssert.ignoreFailingMessages = true; // Destroy() logs in edit mode
            stream._ApplyPage(0, page);
            for (int e = 0; e < 2; e++)
            {
                Assert.AreEqual(Udon.StreamData.StateLoaded, stream.state[e]);
                var rt = stream.targetMaterials[e].mainTexture as RenderTexture;
                Assert.IsNotNull(rt, "material got its own RenderTexture");
                int size = e == 0 ? 256 : 128;
                Assert.AreEqual(size, rt.width);
                var prev = RenderTexture.active;
                RenderTexture.active = rt;
                var read = new Texture2D(size, size, TextureFormat.RGBA32, false, false);
                read.ReadPixels(new Rect(0, 0, size, size), 0, 0);
                RenderTexture.active = prev;
                Color32 got = read.GetPixels32()[3 * size + 10];
                // ±1 for the sRGB decode/encode round trip.
                Assert.AreEqual(10, got.r, 1, "texel copied from texture " + e);
                Assert.AreEqual(3, got.g, 1);
                Assert.AreEqual(200, got.b, 1);
                Object.DestroyImmediate(read);
            }
            stream._Unload(1);
            Assert.AreEqual(stream.entryFallbacks[1], stream.targetMaterials[1].mainTexture);
        }

        [Test]
        public void Rgbm_RoundTripsHdrWithinOnePercent()
        {
            foreach (float v in new[] { 0.02f, 0.3f, 1f, 2.5f, 9f, 15.9f })
            {
                var hdr = new Color(v, v * 0.5f, v * 0.1f);
                Color back = StreamExporter.DecodeRgbm(StreamExporter.EncodeRgbm(hdr));
                Assert.AreEqual(hdr.r, back.r, hdr.r * 0.01f + 1e-3f, "r at " + v);
                Assert.AreEqual(hdr.g, back.g, hdr.g * 0.015f + 1e-3f, "g at " + v);
            }
        }

        [Test]
        public void Lightmap_DecodesIntoRenderTexture_OnRendererBlock_AndUnloadRestoresShipped()
        {
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var go = new GameObject("Stream");
            var shipped = new Texture2D(4, 4);
            try
            {
                var s = go.AddComponent<Udon.StreamData>();
                s.entryUrls = new[] { new VRCUrl("https://example.github.io/lm.png") };
                s.entryFallbacks = new[] { shipped };
                s.entryCenter = new[] { Vector3.zero };
                s.entryExtents = new[] { Vector3.one };
                s.entryTargetStart = new[] { 0, 0 };
                s.targetMaterials = new Material[0];
                s.targetProperties = new string[0];
                s.entryIsLightmap = new[] { true };
                s.entryRendererStart = new[] { 0, 1 };
                s.targetRenderers = new Renderer[] { cube.GetComponent<Renderer>() };
                s.lightmapDecodeMaterial = new Material(Shader.Find("Hidden/StreamData/LightmapDecode"));
                s.lightmapDecodeMaterial.SetFloat("_Range", StreamExporter.RgbmRange);
                s._Init();

                var hdr = new Color(3f, 1.5f, 0.25f);
                var png = new Texture2D(4, 4, TextureFormat.RGBA32, false, false); // downloads are sRGB
                var px = new Color32[16];
                for (int i = 0; i < 16; i++) px[i] = StreamExporter.EncodeRgbm(hdr);
                png.SetPixels32(px);
                png.Apply();
                LogAssert.ignoreFailingMessages = true; // Destroy() logs in edit mode
                s._ApplyLightmap(0, png);

                var block = new MaterialPropertyBlock();
                cube.GetComponent<Renderer>().GetPropertyBlock(block);
                var rt = block.GetTexture("unity_Lightmap") as RenderTexture;
                Assert.IsNotNull(rt, "renderer got the decoded lightmap");
                var prev = RenderTexture.active;
                RenderTexture.active = rt;
                var read = new Texture2D(4, 4, TextureFormat.RGBAFloat, false, true);
                read.ReadPixels(new Rect(0, 0, 4, 4), 0, 0);
                RenderTexture.active = prev;
                Color got = read.GetPixel(1, 1);
                Assert.AreEqual(hdr.r, got.r, 0.05f, "full-HDR decode (PC)");
                Assert.AreEqual(hdr.g, got.g, 0.03f);
                Assert.AreEqual(hdr.b, got.b, 0.01f);

                s._Unload(0);
                cube.GetComponent<Renderer>().GetPropertyBlock(block);
                Assert.AreEqual(shipped, block.GetTexture("unity_Lightmap"));
                Assert.AreEqual(Udon.StreamData.StateFallback, s.state[0]);
            }
            finally
            {
                Object.DestroyImmediate(cube);
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(shipped);
            }
        }

        [Test]
        public void Pick_LoadsNearestFirst_RespectsLoadDistance_AndUnloadsFar()
        {
            var go = new GameObject("Stream");
            try
            {
                var s = go.AddComponent<Udon.StreamData>();
                var mats = new Material[3];
                var fallbacks = new Texture2D[3];
                s.entryUrls = new VRCUrl[3];
                s.entryCenter = new Vector3[3];
                s.entryExtents = new Vector3[3];
                s.entryTargetStart = new[] { 0, 1, 2, 3 };
                s.targetProperties = new[] { "_MainTex", "_MainTex", "_MainTex" };
                for (int e = 0; e < 3; e++)
                {
                    mats[e] = new Material(Shader.Find("Standard"));
                    fallbacks[e] = new Texture2D(4, 4);
                    mats[e].mainTexture = fallbacks[e];
                    s.entryUrls[e] = new VRCUrl("https://example.github.io/" + e + ".png");
                    s.entryCenter[e] = new Vector3(e * 100f, 0f, 0f);
                    s.entryExtents[e] = Vector3.one;
                }
                s.targetMaterials = mats;
                s.entryFallbacks = fallbacks;
                s._Init();

                Assert.AreEqual(2, s._Pick(new Vector3(210f, 0f, 0f)));
                var big = new Texture2D(8, 8);
                s._Apply(2, big);
                Assert.AreEqual(big, mats[2].mainTexture);
                Assert.AreEqual(1, s._Pick(new Vector3(210f, 0f, 0f)), "loaded entries are skipped");

                s.loadDistance = 50f;
                s.unloadFactor = 1.5f;
                Assert.AreEqual(-1, s._Pick(new Vector3(210f, 0f, 0f)), "entry 1 is 109 m away");
                Assert.AreEqual(Udon.StreamData.StateLoaded, s.state[2], "within 75 m: kept");

                LogAssert.ignoreFailingMessages = true; // Destroy() logs in edit mode
                Assert.AreEqual(0, s._Pick(new Vector3(0f, 0f, 0f)));
                Assert.AreEqual(Udon.StreamData.StateFallback, s.state[2], "199 m away: unloaded");
                Assert.AreEqual(fallbacks[2], mats[2].mainTexture);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }
    }
}
