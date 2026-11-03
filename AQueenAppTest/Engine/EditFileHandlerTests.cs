using System.Text.Json;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // EditFileHandler is the file-mutation primitive (compare-and-swap + line-ending
    // preservation + atomic temp-rename + an independent escape guard). It shipped
    // with no dedicated tests.
    [TestClass]
    public class EditFileHandlerTests
    {
        private string _root = null!;
        private EditFileHandler _sut = null!;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-edit-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_root, "src"));
            _sut = new EditFileHandler();
        }

        [TestCleanup]
        public void Cleanup()
        {
            DirectoryLinks.DeleteLinksUnder(_root);
            try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
            try { Directory.Delete(_root + "-evil", recursive: true); } catch { /* best-effort */ }
            try { Directory.Delete(_root + "-outside", recursive: true); } catch { /* best-effort */ }
        }

        private static JsonElement Input(string path, string oldContent, string newContent)
            => JsonSerializer.SerializeToElement(new { path, oldContent, newContent });

        private Task<HandlerResult> Edit(string path, string oldC, string newC)
            => _sut.ExecuteAsync(Input(path, oldC, newC), ContractFactory.IdeContract(_root), CancellationToken.None);

        [TestMethod]
        public async Task PreservesCrlfAndTrailingNewline()
        {
            var file = Path.Combine(_root, "src", "a.cs");
            await File.WriteAllTextAsync(file, "line1\r\nline2\r\n"); // CRLF + trailing
            var res = await Edit("src/a.cs", "line1\nline2", "x\ny"); // model sends LF, no trailing

            Assert.IsTrue(res.Ok, res.Error);
            Assert.AreEqual("x\r\ny\r\n", await File.ReadAllTextAsync(file)); // convention re-applied
        }

        [TestMethod]
        public async Task PreservesLf_NoTrailingNewline()
        {
            var file = Path.Combine(_root, "src", "b.cs");
            await File.WriteAllTextAsync(file, "a\nb"); // LF, no trailing
            var res = await Edit("src/b.cs", "a\nb", "c\nd");

            Assert.IsTrue(res.Ok, res.Error);
            Assert.AreEqual("c\nd", await File.ReadAllTextAsync(file)); // no trailing added
        }

        [TestMethod]
        public async Task ReportsSha256OfWrittenBytes()
        {
            var file = Path.Combine(_root, "src", "h.cs");
            await File.WriteAllTextAsync(file, "a\r\nb\r\n");
            var res = await Edit("src/h.cs", "a\nb", "c\nd");

            Assert.IsTrue(res.Ok, res.Error);
            Assert.AreEqual(
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(file))),
                res.Output.GetProperty("sha256").GetString());
        }

        [TestMethod]
        public async Task CasMismatch_DoesNotWrite()
        {
            var file = Path.Combine(_root, "src", "c.cs");
            await File.WriteAllTextAsync(file, "real");
            var res = await Edit("src/c.cs", "stale", "new");

            Assert.IsFalse(res.Ok);
            Assert.AreEqual("real", await File.ReadAllTextAsync(file)); // untouched
        }

        [TestMethod]
        public async Task CasToleratesLineEndingAndTrailingDrift()
        {
            var file = Path.Combine(_root, "src", "d.cs");
            await File.WriteAllTextAsync(file, "a\r\nb\r\n");   // CRLF + trailing
            var res = await Edit("src/d.cs", "a\nb", "z");      // oldContent: LF, no trailing

            Assert.IsTrue(res.Ok, res.Error); // formatting-only drift must still match
        }

        [TestMethod]
        public async Task NoOp_IdenticalContent_RejectedAndUnchanged()
        {
            var file = Path.Combine(_root, "src", "noop.cs");
            await File.WriteAllTextAsync(file, "a\nb\n");
            var res = await Edit("src/noop.cs", "a\nb", "a\nb"); // newContent == oldContent: true no-op

            Assert.IsFalse(res.Ok);
            StringAssert.Contains(res.Error, "no-op");
            Assert.AreEqual("a\nb\n", await File.ReadAllTextAsync(file)); // untouched
        }

        [TestMethod]
        public async Task NoOp_FormattingOnlyChange_Rejected()
        {
            var file = Path.Combine(_root, "src", "fmt.cs");
            await File.WriteAllTextAsync(file, "a\nb\n");        // LF
            var res = await Edit("src/fmt.cs", "a\nb", "a\r\nb"); // CRLF only — canonically identical

            Assert.IsFalse(res.Ok);
            StringAssert.Contains(res.Error, "no-op");
            Assert.AreEqual("a\nb\n", await File.ReadAllTextAsync(file)); // untouched
        }

        [TestMethod]
        public async Task SiblingPrefixPath_RejectedAsEscape()
        {
            // Defense-in-depth: the handler's own guard must reject a path resolving to a
            // SIBLING dir that shares a name-prefix ("...-evil"), independent of the
            // dispatcher's '..' guard. Pre-fix StartsWith(root) wrongly let this through.
            var evil = _root + "-evil";
            Directory.CreateDirectory(evil);
            var victim = Path.Combine(evil, "x.cs");
            await File.WriteAllTextAsync(victim, "secret");

            var siblingName = Path.GetFileName(_root) + "-evil";
            var res = await Edit($"../{siblingName}/x.cs", "secret", "hacked");

            Assert.IsFalse(res.Ok, "a path escaping workingDir to a sibling-prefix dir must be rejected");
            StringAssert.Contains(res.Error, "escaped");
            Assert.AreEqual("secret", await File.ReadAllTextAsync(victim)); // never written
        }

        [TestMethod]
        public async Task StreamSuffixOnJunctionToOutside_Refused_AndOutsideUntouched()
        {
            var outside = _root + "-outside";
            Directory.CreateDirectory(outside);
            var secret = Path.Combine(outside, "secret.txt");
            await File.WriteAllTextAsync(secret, "secret");
            DirectoryLinks.CreateOrInconclusive(Path.Combine(_root, "src", "link"), outside);

            var res = await Edit("src/link::$INDEX_ALLOCATION/secret.txt", "secret", "pwned");

            Assert.IsFalse(res.Ok, "a stream suffix must not hide a junction from the containment check");
            Assert.AreEqual("secret", await File.ReadAllTextAsync(secret));
        }
    }
}
