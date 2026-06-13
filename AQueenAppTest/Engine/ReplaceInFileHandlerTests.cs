using System.Text.Json;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ReplaceInFileHandler is the targeted find/replace mutation primitive
    // (AB#538). Its safety property is the exactly-one-match guard: it writes
    // only when oldString occurs exactly once (matched in LF-space), preserving
    // the file's line-ending convention and trailing-newline presence.
    [TestClass]
    public class ReplaceInFileHandlerTests
    {
        private string _root = null!;
        private ReplaceInFileHandler _sut = null!;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-replace-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_root, "src"));
            _sut = new ReplaceInFileHandler();
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
            try { Directory.Delete(_root + "-evil", recursive: true); } catch { /* best-effort */ }
        }

        private static JsonElement Input(string path, string oldString, string newString)
            => JsonSerializer.SerializeToElement(new { path, oldString, newString });

        private Task<HandlerResult> Replace(string path, string oldS, string newS)
            => _sut.ExecuteAsync(Input(path, oldS, newS), ContractFactory.IdeContract(_root), CancellationToken.None);

        [TestMethod]
        public async Task SingleMatch_Replaces_ContentCorrect()
        {
            var file = Path.Combine(_root, "src", "a.cs");
            await File.WriteAllTextAsync(file, "int x = 1;\nint y = 2;\n");
            var res = await Replace("src/a.cs", "int x = 1;", "int x = 99;");

            Assert.IsTrue(res.Ok, res.Error);
            Assert.AreEqual(1, res.Output.GetProperty("occurrencesReplaced").GetInt32());
            Assert.AreEqual("int x = 99;\nint y = 2;\n", await File.ReadAllTextAsync(file));
        }

        [TestMethod]
        public async Task NotFound_DoesNotWrite()
        {
            var file = Path.Combine(_root, "src", "b.cs");
            await File.WriteAllTextAsync(file, "real");
            var res = await Replace("src/b.cs", "missing", "new");

            Assert.IsFalse(res.Ok);
            StringAssert.Contains(res.Error, "not found");
            Assert.AreEqual("real", await File.ReadAllTextAsync(file)); // untouched
        }

        [TestMethod]
        public async Task MultipleMatches_RejectedAsAmbiguous()
        {
            var file = Path.Combine(_root, "src", "c.cs");
            await File.WriteAllTextAsync(file, "x\nx\n"); // "x" occurs twice
            var res = await Replace("src/c.cs", "x", "y");

            Assert.IsFalse(res.Ok);
            StringAssert.Contains(res.Error, "matches 2 times");
            Assert.AreEqual("x\nx\n", await File.ReadAllTextAsync(file)); // untouched
        }

        [TestMethod]
        public async Task NoOp_OldEqualsNew_Rejected()
        {
            var file = Path.Combine(_root, "src", "noop.cs");
            await File.WriteAllTextAsync(file, "a\nb\n");
            var res = await Replace("src/noop.cs", "a", "a");

            Assert.IsFalse(res.Ok);
            StringAssert.Contains(res.Error, "no-op");
            Assert.AreEqual("a\nb\n", await File.ReadAllTextAsync(file)); // untouched
        }

        [TestMethod]
        public async Task PreservesCrlfAndTrailingNewline()
        {
            var file = Path.Combine(_root, "src", "d.cs");
            await File.WriteAllTextAsync(file, "line1\r\nline2\r\n"); // CRLF + trailing
            var res = await Replace("src/d.cs", "line1\nline2", "x\ny"); // model sends LF

            Assert.IsTrue(res.Ok, res.Error);
            Assert.AreEqual("x\r\ny\r\n", await File.ReadAllTextAsync(file)); // convention re-applied
        }

        [TestMethod]
        public async Task PreservesLf_NoTrailingNewline()
        {
            var file = Path.Combine(_root, "src", "e.cs");
            await File.WriteAllTextAsync(file, "a\nb"); // LF, no trailing
            var res = await Replace("src/e.cs", "a\nb", "c\nd");

            Assert.IsTrue(res.Ok, res.Error);
            Assert.AreEqual("c\nd", await File.ReadAllTextAsync(file)); // no trailing added
        }

        [TestMethod]
        public async Task SiblingPrefixPath_RejectedAsEscape()
        {
            // Defense-in-depth: the handler's own guard must reject a path resolving to a
            // SIBLING dir that shares a name-prefix ("...-evil"), independent of the
            // dispatcher's '..' guard.
            var evil = _root + "-evil";
            Directory.CreateDirectory(evil);
            var victim = Path.Combine(evil, "x.cs");
            await File.WriteAllTextAsync(victim, "secret");

            var siblingName = Path.GetFileName(_root) + "-evil";
            var res = await Replace($"../{siblingName}/x.cs", "secret", "hacked");

            Assert.IsFalse(res.Ok, "a path escaping workingDir to a sibling-prefix dir must be rejected");
            StringAssert.Contains(res.Error, "escaped");
            Assert.AreEqual("secret", await File.ReadAllTextAsync(victim)); // never written
        }
    }
}
