using System;
using System.IO;
using System.Net;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace LogicCuteGuy.StreamData.Editor
{
    /// <summary>
    /// Editor-only HTTP server for testing streaming without a host: serves the scene's Export~ folder on the port of
    /// a localhost Base Url (http://localhost:&lt;port&gt;/) and logs every request, so download order shows in the
    /// Console. Bound to localhost only. Keeps running across domain reloads (entering Play mode) until stopped.
    /// </summary>
    [InitializeOnLoad]
    internal static class StreamTestServer
    {
        private const string KeyDir = "StreamData.TestServer.Dir";
        private const string KeyPort = "StreamData.TestServer.Port";
        private static HttpListener _listener;

        public static bool Running => _listener != null;
        public static int Port => SessionState.GetInt(KeyPort, 0);
        public static string Dir => SessionState.GetString(KeyDir, "");

        static StreamTestServer()
        {
            AssemblyReloadEvents.beforeAssemblyReload += Close;
            EditorApplication.quitting += Close;
            string dir = SessionState.GetString(KeyDir, "");
            if (dir.Length > 0) Open(dir, Port); // was running before this domain reload
        }

        /// <summary>Port of a localhost/127.0.0.1 Base Url, or 0 when it isn't one.</summary>
        public static int LocalPort(string baseUrl)
        {
            if (!Uri.TryCreate(baseUrl ?? "", UriKind.Absolute, out Uri uri) || uri.Scheme != "http" || !uri.IsLoopback) return 0;
            return uri.Port;
        }

        public static void Start(string dir, int port)
        {
            Stop();
            SessionState.SetString(KeyDir, dir);
            SessionState.SetInt(KeyPort, port);
            Open(dir, port);
        }

        public static void Stop()
        {
            SessionState.EraseString(KeyDir);
            Close();
        }

        private static void Open(string dir, int port)
        {
            try
            {
                var listener = new HttpListener();
                listener.Prefixes.Add("http://localhost:" + port + "/");
                listener.Prefixes.Add("http://127.0.0.1:" + port + "/");
                listener.Start();
                _listener = listener;
                new Thread(() => Serve(listener, dir)) { IsBackground = true, Name = "StreamData test server" }.Start();
                Debug.Log("[StreamData] Test server on http://localhost:" + port + "/ serving " + dir);
            }
            catch (Exception e)
            {
                SessionState.EraseString(KeyDir);
                Debug.LogError("[StreamData] Test server couldn't start on port " + port + ": " + e.Message);
            }
        }

        private static void Close()
        {
            if (_listener == null) return;
            try { _listener.Close(); } catch (Exception) { }
            _listener = null;
        }

        private static void Serve(HttpListener listener, string dir)
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = listener.GetContext(); }
                catch (Exception) { return; } // closed
                try
                {
                    // Files directly in Export~ only: GetFileName drops any path, so "../" can't leave the folder.
                    string name = Path.GetFileName(Uri.UnescapeDataString(ctx.Request.Url.AbsolutePath));
                    string path = Path.Combine(dir, name);
                    int status = name.Length > 0 && File.Exists(path) ? 200 : 404;
                    ctx.Response.StatusCode = status;
                    if (status == 200)
                    {
                        byte[] data = File.ReadAllBytes(path);
                        ctx.Response.ContentType = ContentType(name);
                        ctx.Response.ContentLength64 = data.Length;
                        if (ctx.Request.HttpMethod != "HEAD") ctx.Response.OutputStream.Write(data, 0, data.Length);
                    }
                    ctx.Response.Close();
                    string line = "[StreamData] Test server " + DateTime.Now.ToString("HH:mm:ss.f") + " " + ctx.Request.HttpMethod + " /" + name + " " + status;
                    if (status == 200) Debug.Log(line);
                    else Debug.LogWarning(line);
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[StreamData] Test server request failed: " + e.Message);
                }
            }
        }

        private static string ContentType(string name)
        {
            switch (Path.GetExtension(name).ToLowerInvariant())
            {
                case ".png": return "image/png";
                case ".jpg": case ".jpeg": return "image/jpeg";
                case ".json": return "application/json";
                default: return "application/octet-stream";
            }
        }

        /// <summary>Start/Stop button for the StreamData inspector.</summary>
        public static void DrawButton(Udon.StreamData stream)
        {
            if (Running)
            {
                if (GUILayout.Button("Stop Test Server (localhost:" + Port + ")")) Stop();
                return;
            }
            int port = LocalPort(stream.baseUrl);
            string scenePath = stream.gameObject.scene.path;
            using (new EditorGUI.DisabledScope(port == 0 || string.IsNullOrEmpty(scenePath)))
                if (GUILayout.Button(new GUIContent("Start Test Server",
                        port == 0 ? "Set Base Url to http://localhost:<port>/ to test without a host."
                            : "Serves this scene's Export~ folder on http://localhost:" + port + "/ and logs each request.")))
                {
                    string dir = StreamExporter.ExportDir(scenePath);
                    if (!Directory.Exists(dir)) Debug.LogWarning("[StreamData] Nothing exported yet; click Export Stream first.", stream);
                    else Start(dir, port);
                }
        }
    }
}
