using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using LogicCuteGuy.StreamData.Editor;
using NUnit.Framework;

namespace LogicCuteGuy.StreamData.Tests
{
    public class PackageTests
    {
        private string _root;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "StreamDataPackageTest_" + System.Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(_root, "Export~"));
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }

        [Test]
        public void Package_ZipsExportWithHostFiles_RefusesLocalhost_ReportsDroppedFiles()
        {
            string export = Path.Combine(_root, "Export~");
            string package = Path.Combine(_root, "Package~");
            File.WriteAllText(Path.Combine(export, StreamExporter.ManifestFile), "{\"format\":1}");
            File.WriteAllBytes(Path.Combine(export, "a.png"), new byte[] { 1, 2, 3 });
            File.WriteAllBytes(Path.Combine(export, "blocks.bin"), new byte[16]);

            Assert.Throws<System.InvalidOperationException>(() =>
                StreamPackager.Package(export, package, "http://localhost:8765/", "S", out _), "localhost URL would ship a world nobody can stream");
            Assert.Throws<System.InvalidOperationException>(() =>
                StreamPackager.Package(export, package, "", "S", out _));

            string zip = StreamPackager.Package(export, package, "https://me.github.io/w/", "S", out List<string> dropped);
            Assert.IsEmpty(dropped);
            var entries = new Dictionary<string, string>();
            using (ZipArchive a = ZipFile.OpenRead(zip))
                foreach (ZipArchiveEntry e in a.Entries)
                    using (var r = new StreamReader(e.Open()))
                        entries[e.FullName] = r.ReadToEnd();
            CollectionAssert.AreEquivalent(new[] { "a.png", "blocks.bin", StreamExporter.ManifestFile, "files.txt", ".nojekyll", "_headers" }, entries.Keys);
            StringAssert.Contains("a.png\t3\t5289df737df57326fcdd22597afb1fac\n", entries["files.txt"]); // md5 of 01 02 03
            StringAssert.Contains("Cache-Control: no-cache", entries["_headers"]);

            File.Delete(Path.Combine(export, "a.png"));
            StreamPackager.Package(export, package, "https://me.github.io/w/", "S", out dropped);
            CollectionAssert.AreEqual(new[] { "a.png" }, dropped, "a world uploaded with the last export may still request it");
        }
    }
}
