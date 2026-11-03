using System.Text.Json;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Runtime;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ReadFileHandler resolves a path inside workingDir and reads it. It carries an
    // independent escape guard (defense-in-depth) on top of the dispatcher's '..' check.
    [TestClass]
    public class ReadFileHandlerTests
    {
        private string _root = null!;
        private ReadFileHandler _sut = null!;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-read-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_root, "src"));
            _sut = new ReadFileHandler();
        }

        [TestCleanup]
        public void Cleanup()
        {
            DirectoryLinks.DeleteLinksUnder(_root);
            try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
            try { Directory.Delete(_root + "-evil", recursive: true); } catch { /* best-effort */ }
            try { Directory.Delete(_root + "-outside", recursive: true); } catch { /* best-effort */ }
        }

        private static JsonElement Input(string path)
            => JsonSerializer.SerializeToElement(new { path });

        private Task<HandlerResult> Read(string path)
            => _sut.ExecuteAsync(Input(path), ContractFactory.IdeContract(_root), CancellationToken.None);

        [TestMethod]
        public async Task SiblingPrefixPath_RejectedAsEscape()
        {
            // Defense-in-depth: the handler's own guard must reject a path resolving to a
            // SIBLING dir that shares a name-prefix ("...-evil"), independent of the
            // dispatcher's '..' guard. Pre-fix StartsWith(root) wrongly let this through.
            var evil = _root + "-evil";
            Directory.CreateDirectory(evil);
            var secret = Path.Combine(evil, "x.cs");
            await File.WriteAllTextAsync(secret, "secret");

            var siblingName = Path.GetFileName(_root) + "-evil";
            var res = await Read($"../{siblingName}/x.cs");

            Assert.IsFalse(res.Ok, "a path escaping workingDir to a sibling-prefix dir must be rejected");
            StringAssert.Contains(res.Error, "escaped");
        }

        [TestMethod]
        public async Task InRootFile_Read()
        {
            await File.WriteAllTextAsync(Path.Combine(_root, "src", "A.cs"), "inside");

            var res = await Read("src/A.cs");

            Assert.IsTrue(res.Ok, res.Error);
            Assert.AreEqual("inside", res.Output.GetProperty("content").GetString());
        }

        [TestMethod]
        public async Task JunctionToOutside_RefusedAsEscape()
        {
            var outside = _root + "-outside";
            Directory.CreateDirectory(outside);
            await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "secret");
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_root, "src", "link"), outside);

            var res = await Read("src/link/secret.txt");

            Assert.IsFalse(res.Ok, "a read through a junction resolving outside workingDir must be refused");
            StringAssert.Contains(res.Error, "escaped");
            Assert.AreEqual("{}", res.Output.GetRawText());
        }

        [TestMethod]
        public async Task JunctionToInside_Read()
        {
            Directory.CreateDirectory(Path.Combine(_root, "target"));
            await File.WriteAllTextAsync(Path.Combine(_root, "target", "A.cs"), "inside");
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_root, "src", "link"), Path.Combine(_root, "target"));

            var res = await Read("src/link/A.cs");

            Assert.IsTrue(res.Ok, res.Error);
            Assert.AreEqual("inside", res.Output.GetProperty("content").GetString());
        }

        [TestMethod]
        [DataRow("src/link::$INDEX_ALLOCATION/secret.txt")]
        [DataRow("src/link:$I30:$INDEX_ALLOCATION/secret.txt")]
        public async Task StreamSuffixOnJunctionToOutside_Refused(string path)
        {
            var outside = _root + "-outside";
            Directory.CreateDirectory(outside);
            await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "secret");
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_root, "src", "link"), outside);

            var res = await Read(path);

            Assert.IsFalse(res.Ok, "a stream suffix must not hide a junction from the containment check");
            Assert.AreEqual("{}", res.Output.GetRawText());
        }

        [TestMethod]
        public async Task UnstattableJunctionToOutside_Refused()
        {
            var outside = _root + "-outside";
            Directory.CreateDirectory(outside);
            await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "secret");
            var box = Path.Combine(_root, "src", "box");
            Directory.CreateDirectory(box);
            var link = Path.Combine(box, "j");
            DirectoryLinks.CreateOrInconclusive(link, outside);

            HandlerResult res;
            using (DirectoryLinks.DenyStatOrInconclusive(box, link, Path.Combine(link, "secret.txt")))
            {
                res = await Read("src/box/j/secret.txt");
            }

            Assert.IsFalse(res.Ok, "a link that cannot be statted must fail the containment check closed");
            Assert.AreEqual("{}", res.Output.GetRawText());
        }
    }
}
