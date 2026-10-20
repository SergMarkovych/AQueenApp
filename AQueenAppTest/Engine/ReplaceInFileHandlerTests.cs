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

        [TestMethod]
        public async Task SymlinkUnderRoot_RejectedAsEscape()
        {
            // A symlink/junction UNDER workingDir pointing OUTSIDE it passes the lexical
            // GetFullPath+StartsWith gate (GetFullPath does not resolve reparse points);
            // the resolve-final-target check must catch it. Symlink creation needs
            // privileges (Developer Mode / admin) that may not exist in the test env, so
            // guard: only assert when the link could actually be created.
            var evil = _root + "-evil";
            Directory.CreateDirectory(evil);
            var victim = Path.Combine(evil, "x.cs");
            await File.WriteAllTextAsync(victim, "secret");

            Directory.CreateDirectory(Path.Combine(_root, "src"));
            var linkDir = Path.Combine(_root, "src", "link");
            var linkCreated = false;
            try
            {
                Directory.CreateSymbolicLink(linkDir, evil);
                linkCreated = Directory.Exists(linkDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // Symbolic links need Developer Mode/admin; a directory JUNCTION does not.
                // Fall back to `mklink /J` so the escape is actually exercised everywhere
                // (including dev machines and CI agents without symlink privilege).
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkDir}\" \"{evil}\"")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    };
                    using var proc = System.Diagnostics.Process.Start(psi)!;
                    await proc.WaitForExitAsync();
                    linkCreated = Directory.Exists(linkDir);
                }
                catch
                {
                    // fall through to Inconclusive below
                }

                if (!linkCreated)
                {
                    Assert.Inconclusive($"neither symlink nor junction could be created here: {ex.GetType().Name}");
                }
            }

            if (!linkCreated)
            {
                Assert.Inconclusive("link creation reported success but no link present");
            }

            var res = await Replace("src/link/x.cs", "secret", "hacked");

            Assert.IsFalse(res.Ok, "a path resolving through a symlink to outside workingDir must be rejected");
            StringAssert.Contains(res.Error, "escaped");
            Assert.AreEqual("secret", await File.ReadAllTextAsync(victim)); // outside file unchanged
        }

        [TestMethod]
        public async Task EmptyOldString_NotFound()
        {
            var file = Path.Combine(_root, "src", "empty.cs");
            await File.WriteAllTextAsync(file, "content\n");
            var res = await Replace("src/empty.cs", "", "x");

            Assert.IsFalse(res.Ok);
            StringAssert.Contains(res.Error, "not found");
            Assert.AreEqual("content\n", await File.ReadAllTextAsync(file)); // untouched
        }

        [TestMethod]
        public async Task CrOnlyFile_RoundTripsCorrectly()
        {
            var file = Path.Combine(_root, "src", "cr.cs");
            await File.WriteAllTextAsync(file, "a\rb\rc\r"); // CR-only line endings + trailing
            var res = await Replace("src/cr.cs", "b", "B"); // model sends a plain token

            Assert.IsTrue(res.Ok, res.Error);
            Assert.AreEqual("a\rB\rc\r", await File.ReadAllTextAsync(file)); // CR convention preserved
        }

        [TestMethod]
        public async Task MultiLineOldString_LfMatchesCrlfFile()
        {
            var file = Path.Combine(_root, "src", "multi.cs");
            await File.WriteAllTextAsync(file, "one\r\ntwo\r\nthree\r\n"); // CRLF
            var res = await Replace("src/multi.cs", "one\ntwo", "X\nY"); // model sent LF for a span crossing CRLF

            Assert.IsTrue(res.Ok, res.Error);
            Assert.AreEqual("X\r\nY\r\nthree\r\n", await File.ReadAllTextAsync(file)); // convention re-applied
        }

        [TestMethod]
        public async Task SpecialChars_MatchedLiterally()
        {
            // Pins IndexOf-not-regex behavior: $, \, {, " are literal, not metacharacters.
            var file = Path.Combine(_root, "src", "special.cs");
            await File.WriteAllTextAsync(file, "var s = \"$x\\{y}\";\n");
            var res = await Replace("src/special.cs", "\"$x\\{y}\"", "\"plain\"");

            Assert.IsTrue(res.Ok, res.Error);
            Assert.AreEqual("var s = \"plain\";\n", await File.ReadAllTextAsync(file));
        }

        [TestMethod]
        public async Task NoOpByResult_IdenticalBytes_Rejected()
        {
            // oldString != newString as raw strings, but both differ only by a trailing
            // newline that the file's convention re-application collapses, so the resulting
            // bytes equal the file on disk. The handler must reject it as a no-op and leave
            // the file untouched (whether caught by the oldString==newString guard or the
            // result-vs-disk backstop — both report "no-op").
            var file = Path.Combine(_root, "src", "result.cs");
            await File.WriteAllTextAsync(file, "a\nb\n"); // LF + trailing
            var res = await Replace("src/result.cs", "b\n", "b"); // raw strings differ; net bytes identical

            Assert.IsFalse(res.Ok);
            StringAssert.Contains(res.Error, "no-op");
            Assert.AreEqual("a\nb\n", await File.ReadAllTextAsync(file)); // untouched
        }

        // The diff snapshotter replays replace_in_file through FileEditing.ReplaceExactlyOnce,
        // so the pure function must reproduce exactly what the handler wrote and reported.
        [TestMethod]
        public async Task ReplaceExactlyOnce_MatchesHandlerWrittenContentAndBytes()
        {
            const string original = "first\r\nsecond\r\nthird\r\n";
            var file = Path.Combine(_root, "src", "parity.cs");
            await File.WriteAllTextAsync(file, original);

            var replayed = FileEditing.ReplaceExactlyOnce(original, "first\nsecond", "first\nchanged");
            var res = await Replace("src/parity.cs", "first\nsecond", "first\nchanged");

            Assert.IsTrue(res.Ok, res.Error);
            Assert.AreEqual(1, replayed.MatchCount);
            Assert.AreEqual("first\r\nchanged\r\nthird\r\n", replayed.Content);
            Assert.AreEqual(replayed.Content, await File.ReadAllTextAsync(file));
            Assert.AreEqual(
                System.Text.Encoding.UTF8.GetByteCount(replayed.Content),
                res.Output.GetProperty("bytesWritten").GetInt32());
        }

        [TestMethod]
        public async Task ReportsSha256OfWrittenBytes()
        {
            var file = Path.Combine(_root, "src", "hash.cs");
            await File.WriteAllTextAsync(file, "a = 1;\r\nxyz\r\n");

            var res = await Replace("src/hash.cs", "a = 1;", "a = 2;");

            Assert.IsTrue(res.Ok, res.Error);
            Assert.AreEqual(
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(file))),
                res.Output.GetProperty("sha256").GetString());
        }
    }
}
