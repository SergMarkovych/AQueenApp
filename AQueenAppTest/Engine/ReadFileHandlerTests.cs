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
            try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
            try { Directory.Delete(_root + "-evil", recursive: true); } catch { /* best-effort */ }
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
    }
}
