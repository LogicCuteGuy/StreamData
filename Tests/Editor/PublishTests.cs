using System.IO;
using LogicCuteGuy.StreamData.Editor;
using NUnit.Framework;
using UnityEngine;

namespace LogicCuteGuy.StreamData.Tests
{
    public class PublishTests
    {
        private string _root;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "StreamDataPublishTest_" + System.Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TearDown]
        public void TearDown()
        {
            if (!Directory.Exists(_root)) return;
            foreach (string f in Directory.GetFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); // git objects are read-only
            Directory.Delete(_root, true);
        }

        [Test]
        public void BaseUrl_OneSiteManyWorldFolders()
        {
            PublishSettings s = PublishSettings.instance; // a singleton: change it in memory, restore, never save
            string saved = JsonUtility.ToJson(s);
            try { Check(s); }
            finally { JsonUtility.FromJsonOverwrite(saved, s); }
        }

        [Test]
        public void Settings_ReadOldAsset()
        {
            var s = new PublishSettings();
            s.ReadOld(new[] { "MonoBehaviour:", "  target: 1", "  githubRepo: me/worlds", "  publishOnUpload: 0", "  worlds: []" });
            Assert.AreEqual(PublishSettings.Target.GitHubPages, s.target);
            Assert.AreEqual("me/worlds", s.githubRepo);
            Assert.IsFalse(s.publishOnBuild);
            Assert.AreEqual("main", s.githubBranch, "absent keys keep defaults");
        }

        private static void Check(PublishSettings s)
        {
            s.target = PublishSettings.Target.GitHubPages;
            s.githubRepo = "LogicCuteGuy/worlds";
            Assert.AreEqual("https://logiccuteguy.github.io/worlds/", s.SiteRoot());
            s.githubRepo = "LogicCuteGuy/LogicCuteGuy.github.io";
            Assert.AreEqual("https://logiccuteguy.github.io/", s.SiteRoot(), "user site repo is served at the root");
            s.customDomain = "https://w.example.com";
            Assert.AreEqual("https://w.example.com/", s.SiteRoot());
            s.target = PublishSettings.Target.SelfHost;
            s.hostUrl = "https://cdn.example.com";
            Assert.AreEqual("https://cdn.example.com/", s.SiteRoot());
            s.githubRepo = "nope";
            s.target = PublishSettings.Target.GitHubPages;
            s.customDomain = "";
            Assert.AreEqual("", s.SiteRoot(), "incomplete repo");
            Assert.AreEqual("My-World-2", PublishSettings.CleanFolder("My World 2"));
            Assert.AreEqual("a-b", PublishSettings.CleanFolder("../a/b"));
            Assert.AreEqual("ipc-world", PublishSettings.CleanFolder("ipc"), "the host's own routes");
        }

        [Test]
        public void PublishGitHub_TwoWorldsOneRepo_NeverDeletes()
        {
            // A local bare repo stands in for GitHub; the work dir is already a clone, so gh isn't needed.
            string bare = Path.Combine(_root, "origin.git");
            string work = Path.Combine(_root, "work");
            StreamPublisher.Run("git", "init -q --bare \"" + bare + "\"", null);
            StreamPublisher.Run("git", "clone -q \"" + bare + "\" \"" + work + "\"", null);

            string exportA = Export("A", "a.png", "AAA");
            string exportB = Export("B", "b.png", "BBB");
            StringAssert.Contains("published 2 file(s)", StreamPublisher.PublishGitHub(exportA, work, "me/worlds", "main", "world-a"));
            StringAssert.Contains("published 2 file(s)", StreamPublisher.PublishGitHub(exportB, work, "me/worlds", "main", "world-b"));
            StringAssert.Contains("up to date", StreamPublisher.PublishGitHub(exportA, work, "me/worlds", "main", "world-a"));

            File.Delete(Path.Combine(exportA, "a.png"));
            File.WriteAllText(Path.Combine(exportA, "a2.png"), "A2");
            StreamPublisher.PublishGitHub(exportA, work, "me/worlds", "main", "world-a");

            string tree = StreamPublisher.Output("git", "--git-dir \"" + bare + "\" ls-tree -r --name-only main");
            CollectionAssert.AreEquivalent(new[]
            {
                ".nojekyll", "world-a/a.png", "world-a/a2.png", "world-a/files.txt", "world-a/" + StreamExporter.ManifestFile,
                "world-b/b.png", "world-b/files.txt", "world-b/" + StreamExporter.ManifestFile,
            }, tree.Split('\n'), "old a.png stays: an uploaded world may still ask for it");
            string list = StreamPublisher.Output("git", "--git-dir \"" + bare + "\" show main:world-a/files.txt");
            StringAssert.Contains("a2.png\t2\t", list);
            StringAssert.DoesNotContain("a.png\t", list.Replace("a2.png", ""), "files.txt lists the current export only");

            // A fresh clone (another PC) picks up where the first left off.
            string work2 = Path.Combine(_root, "work2");
            StreamPublisher.Run("git", "clone -q \"" + bare + "\" \"" + work2 + "\"", null);
            StringAssert.Contains("up to date", StreamPublisher.PublishGitHub(exportB, work2, "me/worlds", "main", "world-b"));
        }

        private string Export(string name, string file, string data)
        {
            string dir = Path.Combine(_root, "Export" + name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, StreamExporter.ManifestFile), "{\"format\":1}");
            File.WriteAllText(Path.Combine(dir, file), data);
            return dir;
        }
    }
}
