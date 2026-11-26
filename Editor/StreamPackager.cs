using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using UnityEngine;

namespace LogicCuteGuy.StreamData.Editor
{
    /// <summary>
    /// Package for Host: zips the scene's Export~ into "&lt;scene&gt;_StreamData/Package~/&lt;scene&gt;_stream_&lt;time&gt;.zip"
    /// for uploading to Base Url (unzip into the GitHub Pages branch, or drop into a CDN upload). Players never see
    /// the zip: VRChat fetches every file on its own, so this is only how the files reach the host. Adds
    /// files.txt (name, size, md5), .nojekyll (GitHub Pages serves files as they are) and _headers
    /// (Cloudflare Pages / Netlify: manifest uncached, so a new layout shows at once).
    /// </summary>
    public static class StreamPackager
    {
        public const string FileList = "files.txt";
        public const string Headers = "/" + StreamExporter.ManifestFile + "\n  Cache-Control: no-cache\n";

        /// <summary>Packages <paramref name="stream"/>'s last export. Returns the zip's path.</summary>
        public static string Package(Udon.StreamData stream)
        {
            string scenePath = stream.gameObject.scene.path;
            if (string.IsNullOrEmpty(scenePath)) throw new System.InvalidOperationException("Save the scene first.");
            string baseUrl = stream.baseUrl ?? "";
            // The URLs players request are the ones baked by the last export, not what the field says now.
            string baked = stream.manifestUrl == null ? "" : stream.manifestUrl.Get();
            if (baked != baseUrl + StreamExporter.ManifestFile)
                throw new System.InvalidOperationException("Base Url changed since the last export; click Export Stream first.");
            string zip = Package(StreamExporter.ExportDir(scenePath), StreamExporter.PackageDir(scenePath), baseUrl,
                Path.GetFileNameWithoutExtension(scenePath), out List<string> dropped);
            if (dropped.Count > 0)
                Debug.LogWarning("[StreamData] The last package had files this one doesn't: " + string.Join(", ", dropped)
                    + ". A world uploaded with that export may still request them; keep them on the host until it's re-uploaded.", stream);
            return zip;
        }

        /// <summary>
        /// Zips every file in <paramref name="exportDir"/> plus files.txt, .nojekyll and _headers into
        /// <paramref name="packageDir"/>. <paramref name="dropped"/> lists files the previous package had and this one
        /// doesn't. Refuses an empty or localhost Base Url (the world would request files nobody can reach).
        /// </summary>
        public static string Package(string exportDir, string packageDir, string baseUrl, string name, out List<string> dropped)
        {
            if (string.IsNullOrEmpty(baseUrl)) throw new System.InvalidOperationException("Base Url is empty.");
            if (StreamTestServer.LocalPort(baseUrl) != 0)
                throw new System.InvalidOperationException("Base Url is localhost (" + baseUrl + "); set the real host URL and Export Stream again.");
            if (!File.Exists(Path.Combine(exportDir, StreamExporter.ManifestFile)))
                throw new System.InvalidOperationException("Nothing exported yet; click Export Stream first.");

            string[] files = ExportFiles(exportDir);
            var list = new StringBuilder(FileListText(files));
            var names = new HashSet<string>();
            foreach (string f in files) names.Add(Path.GetFileName(f));

            Directory.CreateDirectory(packageDir);
            string lastList = Path.Combine(packageDir, FileList);
            dropped = new List<string>();
            if (File.Exists(lastList))
                foreach (string line in File.ReadAllLines(lastList))
                {
                    string n = line.Split('\t')[0];
                    if (n.Length > 0 && !names.Contains(n)) dropped.Add(n);
                }

            string zip = Path.Combine(packageDir, name + "_stream_" + System.DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip");
            using (var archive = new ZipArchive(File.Create(zip), ZipArchiveMode.Create))
            {
                foreach (string f in files) Add(archive, Path.GetFileName(f), File.ReadAllBytes(f));
                Add(archive, FileList, Encoding.UTF8.GetBytes(list.ToString()));
                Add(archive, ".nojekyll", new byte[0]);
                Add(archive, "_headers", Encoding.UTF8.GetBytes(Headers));
            }
            File.WriteAllText(lastList, list.ToString());
            return zip;
        }

        /// <summary>The files of an export, in ordinal name order.</summary>
        public static string[] ExportFiles(string exportDir)
        {
            string[] files = Directory.GetFiles(exportDir);
            System.Array.Sort(files, System.StringComparer.Ordinal);
            return files;
        }

        /// <summary>files.txt: one "name\tsize\tmd5" line per file.</summary>
        public static string FileListText(string[] files)
        {
            var list = new StringBuilder();
            foreach (string f in files)
            {
                byte[] data = File.ReadAllBytes(f);
                list.Append(Path.GetFileName(f)).Append('\t').Append(data.Length).Append('\t').Append(StreamExporter.Md5(data)).Append('\n');
            }
            return list.ToString();
        }

        private static void Add(ZipArchive archive, string name, byte[] data)
        {
            using (Stream s = archive.CreateEntry(name, System.IO.Compression.CompressionLevel.Optimal).Open())
                s.Write(data, 0, data.Length);
        }
    }
}
