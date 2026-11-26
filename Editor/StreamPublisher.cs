using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;

using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using VRC.SDK3.Editor;
using VRC.SDKBase.Editor.BuildPipeline;
using Debug = UnityEngine.Debug;

namespace LogicCuteGuy.StreamData.Editor
{
    /// <summary>Publishes a scene's Export~ to the target in <see cref="PublishSettings"/>.</summary>
    public static class StreamPublisher
    {
        private const long MaxGitHubFile = 100L << 20; // GitHub refuses larger files

        /// <summary>Points every StreamData of the scene at the publish Base Url and exports it.</summary>
        public static void Export(UnityEngine.SceneManagement.Scene scene)
        {
            string baseUrl = PublishSettings.instance.BaseUrl(scene.path);
            if (baseUrl.Length == 0) throw new System.InvalidOperationException("Publish settings are incomplete (Tools > StreamData > Publish).");
            foreach (Udon.StreamData stream in Streams(scene))
            {
                Undo.RecordObject(stream, "Set Base Url");
                stream.baseUrl = baseUrl;
                Debug.Log("[StreamData] " + StreamExporter.Export(stream), stream);
            }
            EditorSceneManager.SaveScene(scene);
        }

        /// <summary>Publishes the last export of every StreamData in the scene. Returns a summary.</summary>
        public static string Publish(UnityEngine.SceneManagement.Scene scene)
        {
            PublishSettings s = PublishSettings.instance;
            string baseUrl = s.BaseUrl(scene.path);
            if (baseUrl.Length == 0) throw new System.InvalidOperationException("Publish settings are incomplete (Tools > StreamData > Publish).");
            Udon.StreamData stream = Streams(scene).FirstOrDefault();
            if (stream == null) throw new System.InvalidOperationException("No StreamData in " + scene.name + ".");
            if (stream.manifestUrl == null || stream.manifestUrl.Get() != baseUrl + StreamExporter.ManifestFile)
                throw new System.InvalidOperationException("The world's baked URLs aren't " + baseUrl + "; Export first.");
            string exportDir = StreamExporter.ExportDir(scene.path);
            string folder = s.Folder(scene.path);
            if (s.target == PublishSettings.Target.GitHubPages)
                return PublishGitHub(exportDir, WorkDir(s.githubRepo), s.githubRepo.Trim(), s.githubBranch.Trim(), folder);
            string zip = StreamPackager.Package(stream);
            return Deploy(zip, s.hostUrl, folder, EditorPrefs.GetString(PublishSettings.TokenKey(s.hostUrl), ""));
        }

        public static IEnumerable<Udon.StreamData> Streams(UnityEngine.SceneManagement.Scene scene) =>
            scene.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<Udon.StreamData>(true));

        /// <summary>The project's clone of the Pages repo (Library is per machine and never committed).</summary>
        public static string WorkDir(string repo) => Path.GetFullPath("Library/StreamDataPublish/" + repo.Trim().Replace('/', '_'));

        /// <summary>
        /// Copies exportDir into &lt;workDir&gt;/&lt;folder&gt;/ of the Pages branch, with files.txt and a root .nojekyll,
        /// commits and pushes. Clones with gh when workDir isn't a clone yet; git authenticates through gh.
        /// Never deletes: a world uploaded with an older export may still request old files.
        /// </summary>
        public static string PublishGitHub(string exportDir, string workDir, string repo, string branch, string folder)
        {
            if (!File.Exists(Path.Combine(exportDir, StreamExporter.ManifestFile))) throw new System.InvalidOperationException("Nothing exported yet.");
            string[] files = StreamPackager.ExportFiles(exportDir);
            foreach (string f in files)
                if (new FileInfo(f).Length >= MaxGitHubFile) throw new System.InvalidOperationException(Path.GetFileName(f) + " is over GitHub's 100 MB file limit.");

            if (!Directory.Exists(Path.Combine(workDir, ".git")))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(workDir));
                Run("gh", "repo clone " + repo + " \"" + workDir + "\" -- --depth 1", null);
            }
            if (Git(workDir, "fetch --depth 1 origin " + branch, false) == null)
            {
                Git(workDir, "checkout -B " + branch + " FETCH_HEAD");
                Git(workDir, "reset --hard FETCH_HEAD");
            }
            else // new repo, or a branch that doesn't exist yet
            {
                Git(workDir, "checkout --orphan " + branch, false);
                Git(workDir, "rm -r -q --cached --ignore-unmatch .", false);
            }

            string dest = Path.Combine(workDir, folder);
            Directory.CreateDirectory(dest);
            foreach (string f in files) File.Copy(f, Path.Combine(dest, Path.GetFileName(f)), true);
            File.WriteAllText(Path.Combine(dest, StreamPackager.FileList), StreamPackager.FileListText(files));
            File.WriteAllText(Path.Combine(workDir, ".nojekyll"), "");

            Git(workDir, "add -A -- \"" + folder + "\" .nojekyll");
            if (Git(workDir, "diff --cached --quiet", false) == null) return "GitHub: " + folder + " already up to date.";
            Git(workDir, "commit -q -m \"StreamData: publish " + folder + "\"");
            Git(workDir, "push -q origin HEAD:" + branch);
            return "GitHub: published " + files.Length + " file(s) to " + repo + "/" + folder + " (" + branch + "). Pages may take a minute to update.";
        }

        /// <summary>PUT the Package for Host zip to &lt;hostUrl&gt;_deploy/&lt;folder&gt; (openworld-host).</summary>
        public static string Deploy(string zip, string hostUrl, string folder, string token)
        {
            if (token.Length == 0) throw new System.InvalidOperationException("No deploy token set for " + hostUrl + " (Tools > StreamData > Publish).");
            string url = hostUrl.TrimEnd('/') + "/_deploy/" + folder;
            using (var client = new HttpClient { Timeout = System.TimeSpan.FromMinutes(10) })
            using (var content = new ByteArrayContent(File.ReadAllBytes(zip)))
            {
                client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                HttpResponseMessage r = System.Threading.Tasks.Task.Run(() => client.PutAsync(url, content)).Result;
                string body = r.Content.ReadAsStringAsync().Result.Trim();
                if (!r.IsSuccessStatusCode) throw new System.InvalidOperationException("Host refused (" + (int)r.StatusCode + "): " + body);
                return "Host: " + body;
            }
        }

        /// <summary>Runs git in dir with gh as the credential helper. Returns null on success, else the error
        /// (throws instead when <paramref name="mustSucceed"/>).</summary>
        private static string Git(string dir, string args, bool mustSucceed = true) =>
            Run("git", "-c credential.helper= -c \"credential.helper=!gh auth git-credential\" " + args, dir, mustSucceed);

        public static string Run(string exe, string args, string dir, bool mustSucceed = true)
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            if (dir != null) psi.WorkingDirectory = dir;
            psi.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
            Process p;
            try { p = Process.Start(psi); }
            catch (System.ComponentModel.Win32Exception) { throw new System.InvalidOperationException(exe + " not found; install it and restart Unity."); }
            using (p)
            {
                var err = p.StandardError.ReadToEndAsync();
                string output = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode == 0) return null;
                string msg = (err.Result + output).Trim();
                if (mustSucceed) throw new System.InvalidOperationException(exe + " failed: " + msg);
                return msg.Length > 0 ? msg : "exit " + p.ExitCode;
            }
        }

        /// <summary>stdout of a command, or the error text.</summary>
        public static string Output(string exe, string args)
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            try
            {
                using (Process p = Process.Start(psi))
                {
                    var err = p.StandardError.ReadToEndAsync();
                    string o = p.StandardOutput.ReadToEnd();
                    p.WaitForExit();
                    return (o + err.Result).Trim();
                }
            }
            catch (System.ComponentModel.Win32Exception) { return exe + " not found"; }
        }
    }

    /// <summary>
    /// Before every VRChat build (Build &amp; Test and Upload; the VRChat client always streams from the host): export
    /// with the publish Base Url, so the world bakes the right URLs, then publish the data. A failure stops the build.
    /// </summary>
    internal sealed class PublishBuildHook : IVRCSDKBuildRequestedCallback
    {
        public int callbackOrder => -100;

        public bool OnBuildRequested(VRCSDKRequestedBuildType type)
        {
            PublishSettings s = PublishSettings.instance;
            if (type != VRCSDKRequestedBuildType.Scene || s.target == PublishSettings.Target.None) return true;
            if (!s.exportBeforeBuild && !s.publishOnBuild) return true;
            var scene = EditorSceneManager.GetActiveScene();
            if (!StreamPublisher.Streams(scene).Any()) return true;
            string step = "Export";
            try
            {
                if (s.exportBeforeBuild) StreamPublisher.Export(scene);
                if (!s.publishOnBuild) return true;
                step = "Publish";
                EditorUtility.DisplayProgressBar("StreamData", "Publishing stream data before the build…", 0.5f);
                Debug.Log("[StreamData] " + StreamPublisher.Publish(scene));
                return true;
            }
            catch (System.Exception e)
            {
                Debug.LogError("[StreamData] " + step + " before build failed, build stopped: " + e.Message);
                EditorUtility.DisplayDialog("StreamData", step + " before build failed, build stopped:\n" + e.Message, "OK");
                return false;
            }
            finally { EditorUtility.ClearProgressBar(); }
        }
    }

    /// <summary>Tools > StreamData > Publish: where the project's worlds publish, and buttons to set it up.</summary>
    internal sealed class PublishWindow : EditorWindow
    {
        private string _status = "";
        private Vector2 _scroll;

        [MenuItem("Tools/StreamData/Publish")]
        private static void Open() => GetWindow<PublishWindow>("StreamData Publish");

        /// <summary>A menu of the gh user's repos (and their orgs'), newest pushed first; picking one sets Repo.</summary>
        private void SelectRepo(PublishSettings s)
        {
            string output = StreamPublisher.Output("gh", "repo list --limit 200 --json nameWithOwner -q .[].nameWithOwner");
            string[] repos = output.Split('\n').Select(l => l.Trim()).Where(l => l.Count(c => c == '/') == 1 && !l.Contains(' ')).ToArray();
            if (repos.Length == 0)
            {
                _status = "No repos listed. gh says: " + output;
                return;
            }
            var menu = new GenericMenu();
            foreach (string r in repos)
                menu.AddItem(new GUIContent(r.Replace("/", "∕")), r == s.githubRepo, () =>
                {
                    s.githubRepo = r;
                    s.SaveNow();
                    Repaint();
                });
            menu.ShowAsContext();
        }

        private void OnGUI()
        {
            PublishSettings s = PublishSettings.instance;
            var scene = EditorSceneManager.GetActiveScene();
            EditorGUI.BeginChangeCheck();
            s.target = (PublishSettings.Target)EditorGUILayout.EnumPopup(new GUIContent("Host", "Where every world of this project publishes its stream data."), s.target);
            if (s.target == PublishSettings.Target.GitHubPages)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    s.githubRepo = EditorGUILayout.TextField(new GUIContent("Repo", "owner/name. One repo holds all your worlds, a folder each. Must be public for free GitHub Pages."), s.githubRepo);
                    if (GUILayout.Button(new GUIContent("Select", "Pick one of your repos (gh repo list)."), GUILayout.Width(60))) SelectRepo(s);
                }
                s.githubBranch = EditorGUILayout.TextField(new GUIContent("Branch", "Branch GitHub Pages serves (Settings > Pages)."), s.githubBranch);
                s.customDomain = EditorGUILayout.TextField(new GUIContent("Custom Domain", "Optional, e.g. https://worlds.example.com/ if Pages uses one. Note: only *.github.io is on VRChat's trusted list."), s.customDomain);
            }
            else if (s.target == PublishSettings.Target.SelfHost)
            {
                s.hostUrl = EditorGUILayout.TextField(new GUIContent("Host Url", "Your openworld-host, e.g. https://cdn.example.com/. Not on VRChat's trusted list: players need Allow Untrusted URLs."), s.hostUrl);
                string key = PublishSettings.TokenKey(s.hostUrl);
                string token = EditorGUILayout.PasswordField(new GUIContent("Deploy Token", "Same as the host's token file. Stored on this PC only (EditorPrefs)."), EditorPrefs.GetString(key, ""));
                if (GUI.changed) EditorPrefs.SetString(key, token);
            }
            if (s.target != PublishSettings.Target.None)
            {
                s.exportBeforeBuild = EditorGUILayout.Toggle(new GUIContent("Export Before Build", "Every VRChat build (also Build & Test) first exports the stream with this Base Url."), s.exportBeforeBuild);
                s.publishOnBuild = EditorGUILayout.Toggle(new GUIContent("Publish On Build", "Every VRChat build (also Build & Test) first publishes the stream data; if that fails, the build stops."), s.publishOnBuild);
                s.playModeLocal = EditorGUILayout.Toggle(new GUIContent("Play Mode Uses Export~", "Editor Play mode reads the scene's Export~ through the local test server instead of the host. Off: Play mode streams from the host like VRChat."), s.playModeLocal);
                EditorGUILayout.Space();
                if (!string.IsNullOrEmpty(scene.path))
                {
                    string folder = EditorGUILayout.DelayedTextField(new GUIContent("World Folder", "This scene's folder on the host."), s.Folder(scene.path));
                    if (folder != s.Folder(scene.path)) s.SetFolder(scene.path, folder);
                    string baseUrl = s.BaseUrl(scene.path);
                    EditorGUILayout.SelectableLabel("Base Url: " + (baseUrl.Length > 0 ? baseUrl : "(incomplete)"), EditorStyles.miniLabel, GUILayout.Height(16));
                }
            }
            if (EditorGUI.EndChangeCheck()) s.SaveNow();

            if (s.target == PublishSettings.Target.GitHubPages)
            {
                EditorGUILayout.BeginHorizontal();
                if (GUILayout.Button("Check gh Login")) _status = StreamPublisher.Output("gh", "auth status");
                if (GUILayout.Button(new GUIContent("Create Repo", "gh repo create <repo> --public"))) _status = StreamPublisher.Output("gh", "repo create " + s.githubRepo.Trim() + " --public --description \"StreamData stream data\"");
                if (GUILayout.Button(new GUIContent("Enable Pages", "Serves <branch> from / with GitHub Pages."))) _status = StreamPublisher.Output("gh",
                    "api -X POST repos/" + s.githubRepo.Trim() + "/pages -f \"source[branch]=" + s.githubBranch.Trim() + "\" -f \"source[path]=/\"");
                EditorGUILayout.EndHorizontal();
            }
            if (s.target != PublishSettings.Target.None && !string.IsNullOrEmpty(scene.path))
            {
                EditorGUILayout.BeginHorizontal();
                if (GUILayout.Button("Export")) _status = Try(() => { StreamPublisher.Export(scene); return "Exported with " + s.BaseUrl(scene.path); });
                if (GUILayout.Button("Publish Now")) _status = Try(() => StreamPublisher.Publish(scene));
                EditorGUILayout.EndHorizontal();
            }
            if (_status.Length > 0)
            {
                _scroll = EditorGUILayout.BeginScrollView(_scroll);
                EditorGUILayout.HelpBox(_status, MessageType.None);
                EditorGUILayout.EndScrollView();
            }
        }

        private static string Try(System.Func<string> f)
        {
            try { return f(); }
            catch (System.Exception e) { return "Failed: " + e.Message; }
        }
    }
}
