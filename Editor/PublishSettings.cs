using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;

namespace LogicCuteGuy.StreamData.Editor
{
    /// <summary>
    /// Where a project's worlds publish their stream data (Tools > StreamData > Publish). One GitHub Pages repo or one
    /// openworld-host holds every world, each in its own folder: Base Url = site root + folder + "/". Saved in
    /// ProjectSettings as JSON (shared with the team); the host's deploy token stays in this machine's EditorPrefs.
    /// Plain JSON, not a ScriptableSingleton: Unity read that asset back as a FallbackEditorWindow (no script
    /// reference), so the settings came back empty after every domain reload.
    /// </summary>
    [System.Serializable]
    public class PublishSettings
    {
        private const string FilePath = "ProjectSettings/StreamDataPublish.json";
        private const string OldFilePath = "ProjectSettings/OpenWorldPublish.asset";
        private static PublishSettings _instance;

        public static PublishSettings instance
        {
            get
            {
                if (_instance != null) return _instance;
                _instance = new PublishSettings();
                if (File.Exists(FilePath)) UnityEngine.JsonUtility.FromJsonOverwrite(File.ReadAllText(FilePath), _instance);
                else if (File.Exists(OldFilePath)) _instance.ReadOld(File.ReadAllLines(OldFilePath));
                return _instance;
            }
        }

        /// <summary>The flat fields of the old YAML asset ("  key: value" lines); world folders were never saved there.</summary>
        public void ReadOld(string[] lines)
        {
            foreach (string line in lines)
            {
                int colon = line.IndexOf(':');
                if (!line.StartsWith("  ") || line.StartsWith("   ") || colon < 0) continue;
                string key = line.Substring(2, colon - 2), value = line.Substring(colon + 1).Trim();
                switch (key)
                {
                    case "target": if (int.TryParse(value, out int t)) target = (Target)t; break;
                    case "githubRepo": githubRepo = value; break;
                    case "githubBranch": githubBranch = value; break;
                    case "customDomain": customDomain = value; break;
                    case "hostUrl": hostUrl = value; break;
                    case "exportBeforeBuild": exportBeforeBuild = value == "1"; break;
                    case "publishOnUpload": publishOnBuild = value == "1"; break;
                }
            }
        }

        public enum Target { None, GitHubPages, SelfHost }

        [System.Serializable]
        public class World
        {
            public string scene;
            public string folder;
        }

        public Target target;
        public string githubRepo = "";
        public string githubBranch = "main";
        public string customDomain = "";
        public string hostUrl = "";
        public bool exportBeforeBuild = true;
        public bool publishOnBuild = true;
        public bool playModeLocal = true;
        public List<World> worlds = new List<World>();

        public void SaveNow() => File.WriteAllText(FilePath, UnityEngine.JsonUtility.ToJson(this, true));

        /// <summary>The scene's folder in the repo/host; defaults to its name with spaces as '-'.</summary>
        public string Folder(string scenePath)
        {
            string guid = AssetDatabase.AssetPathToGUID(scenePath);
            World w = worlds.FirstOrDefault(x => x.scene == guid);
            return w != null && w.folder.Length > 0 ? w.folder : CleanFolder(Path.GetFileNameWithoutExtension(scenePath));
        }

        public void SetFolder(string scenePath, string folder)
        {
            string guid = AssetDatabase.AssetPathToGUID(scenePath);
            World w = worlds.FirstOrDefault(x => x.scene == guid);
            if (w == null) worlds.Add(w = new World { scene = guid });
            w.folder = CleanFolder(folder);
        }

        public static string CleanFolder(string name)
        {
            var sb = new StringBuilder();
            foreach (char c in (name ?? "").Trim())
                sb.Append(char.IsLetterOrDigit(c) && c < 128 || c == '-' || c == '_' ? c : '-');
            string s = sb.ToString().Trim('-');
            return s == "_deploy" || s == "ipc" ? s + "-world" : s;
        }

        /// <summary>The URL the site's root folder is served at, ending in '/', or "" when not set up.</summary>
        public string SiteRoot()
        {
            if (target == Target.SelfHost) return Slash(hostUrl);
            if (target != Target.GitHubPages) return "";
            if (customDomain.Trim().Length > 0) return Slash(customDomain);
            string[] parts = githubRepo.Trim().Split('/');
            if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0) return "";
            string owner = parts[0].ToLowerInvariant();
            // A repo named <owner>.github.io is served at the root of that domain.
            return parts[1].ToLowerInvariant() == owner + ".github.io"
                ? "https://" + owner + ".github.io/"
                : "https://" + owner + ".github.io/" + parts[1] + "/";
        }

        public string BaseUrl(string scenePath)
        {
            string root = SiteRoot();
            string folder = Folder(scenePath);
            return root.Length == 0 || folder.Length == 0 ? "" : root + folder + "/";
        }

        private static string Slash(string url)
        {
            url = (url ?? "").Trim();
            return url.Length == 0 || url.EndsWith("/") ? url : url + "/";
        }

        public static string TokenKey(string hostUrl) => "StreamData.HostToken." + Slash(hostUrl);
    }
}
