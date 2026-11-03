using System.Xml.Linq;
using AQueen.App.Engine.Runtime;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#869: the one NuGet config a host copy restores with, merged from the user-level configs
    // and the copied chain as NuGet merges them.
    [TestClass]
    public class HostTreeCopyRestoreConfigTests
    {
        private string _root;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab869-cfg-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_root, "user"));
            Directory.CreateDirectory(Path.Combine(_root, "repo", "w"));
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // A <clear /> drops what farther files set, a closer item replaces one with the same key,
        // and a section the closer files leave alone (the user's credentials) is kept.
        [TestMethod]
        public async Task Merge_ClearAndCloserItems_AsNuGetMerges()
        {
            var user = await WriteAsync("user/NuGet.Config",
                "<configuration><packageSources><add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" /><add key=\"feed\" value=\"https://feed.example/v3/index.json\" /></packageSources>"
                + "<packageSourceCredentials><feed><add key=\"Username\" value=\"u\" /></feed></packageSourceCredentials></configuration>");
            var repo = await WriteAsync("repo/nuget.config",
                "<configuration><packageSources><clear /><add key=\"local\" value=\"pkgs\" /><add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" /></packageSources></configuration>");
            var working = await WriteAsync("repo/w/nuget.config",
                "<configuration><packageSources><add key=\"local\" value=\"../other\" /></packageSources></configuration>");

            var merged = HostTreeCopy.MergeNuGetConfigs([(user, null), (repo, null), (working, null)]);

            var sources = merged.Root.Element("packageSources").Elements("add").Select(a => ((string)a.Attribute("key"), (string)a.Attribute("value"))).ToList();
            CollectionAssert.AreEqual(
                new[] { ("nuget.org", "https://api.nuget.org/v3/index.json"), ("local", Path.Combine(_root, "repo", "other")) },
                sources);
            Assert.AreEqual("u", (string)merged.Root.Element("packageSourceCredentials").Element("feed").Element("add").Attribute("value"));
        }

        // A relative packages folder is relative to its own file; an absolute path, a URL and an
        // environment variable stay as written.
        [TestMethod]
        public async Task Merge_RelativePathValues_AreMadeAbsoluteAgainstTheirOwnFile()
        {
            var repo = await WriteAsync("repo/nuget.config",
                "<configuration><config><add key=\"globalPackagesFolder\" value=\"packages\" /><add key=\"http_proxy\" value=\"proxy\" /></config>"
                + "<packageSources><add key=\"env\" value=\"%FEEDS%\\local\" /><add key=\"web\" value=\"https://f.example/index.json\" /></packageSources></configuration>");

            var merged = HostTreeCopy.MergeNuGetConfigs([(repo, null)]);

            string Value(string section, string key) => (string)merged.Root.Element(section).Elements("add").Single(a => (string)a.Attribute("key") == key).Attribute("value");
            Assert.AreEqual(Path.Combine(_root, "repo", "packages"), Value("config", "globalPackagesFolder"));
            Assert.AreEqual("proxy", Value("config", "http_proxy"));
            Assert.AreEqual("%FEEDS%\\local", Value("packageSources", "env"));
            Assert.AreEqual("https://f.example/index.json", Value("packageSources", "web"));
        }

        // A missing user config is NuGet's default (nuget.org); a malformed one cannot be merged.
        [TestMethod]
        public async Task Merge_DefaultContentAndMalformedFile()
        {
            var merged = HostTreeCopy.MergeNuGetConfigs([(Path.Combine(_root, "user", "NuGet.Config"), "<configuration><packageSources><add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" /></packageSources></configuration>")]);
            Assert.AreEqual("nuget.org", (string)merged.Root.Element("packageSources").Element("add").Attribute("key"));

            var broken = await WriteAsync("repo/nuget.config", "<configuration><packageSources>");
            Assert.ThrowsExactly<System.Xml.XmlException>(() => HostTreeCopy.MergeNuGetConfigs([(broken, null)]));
        }

        private async Task<string> WriteAsync(string relative, string content)
        {
            var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
            await File.WriteAllTextAsync(path, content);
            return path;
        }
    }
}
