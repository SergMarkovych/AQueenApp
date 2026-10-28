using System.Text;
using System.Text.Json;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Runtime;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#867: create_file adds a new file and nothing else. It refuses a path that
    // already exists in any letter case, so an existing file is only ever changed
    // through edit_file's compare-and-swap or replace_in_file's unique match.
    [TestClass]
    public class CreateFileHandlerTests
    {
        private string _root;
        private string _outside;
        private CreateFileHandler _sut;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-create-{Guid.NewGuid():N}");
            _outside = _root + "-outside";
            Directory.CreateDirectory(Path.Combine(_root, "src"));
            Directory.CreateDirectory(_outside);
            _sut = new CreateFileHandler();
        }

        [TestCleanup]
        public void Cleanup()
        {
            var link = Path.Combine(_root, "src", "link");
            try { if (Directory.Exists(link)) { Directory.Delete(link); } } catch (IOException) { }
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_outside, recursive: true); } catch (IOException) { }
        }

        private Task<HandlerResult> Create(string path, string content)
            => _sut.ExecuteAsync(
                JsonSerializer.SerializeToElement(new { path, content }),
                ContractFactory.IdeContract(_root),
                CancellationToken.None);

        [TestMethod]
        public async Task NewFile_WritesExactContent()
        {
            const string content = "namespace App;\r\n\r\npublic static class Greeter\n{\n    public static string Hi() => \"hi\";\n}";

            var result = await Create("src/Greeter.cs", content);

            Assert.IsTrue(result.Ok, result.Error);
            CollectionAssert.AreEqual(
                Encoding.UTF8.GetBytes(content),
                await File.ReadAllBytesAsync(Path.Combine(_root, "src", "Greeter.cs")));
        }

        [TestMethod]
        public async Task NewFile_ReportsBytesWrittenAndSha256OfWrittenBytes()
        {
            var result = await Create("src/Hash.cs", "class Hash { }\n");

            Assert.IsTrue(result.Ok, result.Error);
            var written = await File.ReadAllBytesAsync(Path.Combine(_root, "src", "Hash.cs"));
            Assert.AreEqual(written.Length, result.Output.GetProperty("bytesWritten").GetInt32());
            Assert.AreEqual(FileEditing.ContentSha256(written), result.Output.GetProperty("sha256").GetString());
            Assert.IsTrue(result.Output.GetProperty("created").GetBoolean());
        }

        [TestMethod]
        public async Task MissingParentDirectories_AreCreatedInsideTheWorkingDir()
        {
            var result = await Create("src/Features/Billing/Invoice.cs", "class Invoice { }");

            Assert.IsTrue(result.Ok, result.Error);
            Assert.AreEqual("class Invoice { }", await File.ReadAllTextAsync(Path.Combine(_root, "src", "Features", "Billing", "Invoice.cs")));
        }

        [TestMethod]
        public async Task ExistingFile_Refused_AndLeftUnchanged()
        {
            var file = Path.Combine(_root, "src", "Existing.cs");
            await File.WriteAllTextAsync(file, "original");

            var result = await Create("src/Existing.cs", "replaced");

            Assert.IsFalse(result.Ok);
            StringAssert.Contains(result.Error, "already exists");
            Assert.AreEqual("original", await File.ReadAllTextAsync(file));
        }

        [TestMethod]
        public async Task ExistingFile_CaseVariant_Refused_AndLeftUnchanged()
        {
            var file = Path.Combine(_root, "src", "Existing.cs");
            await File.WriteAllTextAsync(file, "original");

            var result = await Create("src/EXISTING.cs", "replaced");

            Assert.IsFalse(result.Ok);
            StringAssert.Contains(result.Error, "already exists");
            Assert.AreEqual("original", await File.ReadAllTextAsync(file));
            CollectionAssert.AreEqual(
                new[] { "Existing.cs" },
                Directory.GetFiles(Path.Combine(_root, "src")).Select(Path.GetFileName).ToArray());
        }

        [TestMethod]
        public async Task ExistingDirectory_Refused()
        {
            Directory.CreateDirectory(Path.Combine(_root, "src", "Models"));

            var result = await Create("src/Models", "x");

            Assert.IsFalse(result.Ok);
            StringAssert.Contains(result.Error, "already exists");
            Assert.IsTrue(Directory.Exists(Path.Combine(_root, "src", "Models")));
        }

        [TestMethod]
        [DataRow("../escaped.cs")]
        [DataRow("src/../../escaped.cs")]
        public async Task TraversalOutsideTheWorkingDir_Refused(string path)
        {
            var result = await Create(path, "x");

            Assert.IsFalse(result.Ok);
            StringAssert.Contains(result.Error, "escaped");
            Assert.IsFalse(File.Exists(Path.GetFullPath(Path.Combine(_root, path))));
        }

        [TestMethod]
        public async Task JunctionToOutside_Refused_AndNothingWrittenOutside()
        {
            var link = Path.Combine(_root, "src", "link");
            await LinkOrInconclusive(link, _outside);

            var result = await Create("src/link/Planted.cs", "x");

            Assert.IsFalse(result.Ok);
            StringAssert.Contains(result.Error, "escaped");
            Assert.AreEqual(0, Directory.GetFileSystemEntries(_outside).Length);
        }

        [TestMethod]
        public async Task JunctionToOutside_NestedMissingDirectories_Refused_AndNothingCreatedOutside()
        {
            var link = Path.Combine(_root, "src", "link");
            await LinkOrInconclusive(link, _outside);

            var result = await Create("src/link/deep/er/Planted.cs", "x");

            Assert.IsFalse(result.Ok);
            Assert.AreEqual(0, Directory.GetFileSystemEntries(_outside).Length);
        }

        [TestMethod]
        public async Task ContentAboveTheCap_Refused_AndNothingWritten()
        {
            var content = new string('a', CreateFileHandler.MaxContentBytes + 1);

            var result = await Create("src/Big.cs", content);

            Assert.IsFalse(result.Ok);
            StringAssert.Contains(result.Error, "at most");
            Assert.IsFalse(File.Exists(Path.Combine(_root, "src", "Big.cs")));
        }

        [TestMethod]
        public async Task ContentAtTheCap_Accepted()
        {
            var content = new string('a', CreateFileHandler.MaxContentBytes);

            var result = await Create("src/AtCap.txt", content);

            Assert.IsTrue(result.Ok, result.Error);
            Assert.AreEqual(CreateFileHandler.MaxContentBytes, new FileInfo(Path.Combine(_root, "src", "AtCap.txt")).Length);
        }

        [TestMethod]
        public async Task StreamSuffix_Refused()
        {
            var file = Path.Combine(_root, "src", "Host.cs");
            await File.WriteAllTextAsync(file, "original");

            var result = await Create("src/Host.cs:hidden", "x");

            Assert.IsFalse(result.Ok);
            Assert.AreEqual("original", await File.ReadAllTextAsync(file));
        }

        [TestMethod]
        public async Task ParentIsAFile_Refused_WithoutThrowing()
        {
            await File.WriteAllTextAsync(Path.Combine(_root, "src", "Leaf.cs"), "original");

            var result = await Create("src/Leaf.cs/Child.cs", "x");

            Assert.IsFalse(result.Ok);
            Assert.AreEqual("original", await File.ReadAllTextAsync(Path.Combine(_root, "src", "Leaf.cs")));
        }

        [TestMethod]
        public async Task NoTempFileLeftBehind()
        {
            var result = await Create("src/Clean.cs", "x");

            Assert.IsTrue(result.Ok, result.Error);
            CollectionAssert.AreEqual(
                new[] { "Clean.cs" },
                Directory.GetFiles(Path.Combine(_root, "src")).Select(Path.GetFileName).ToArray());
        }

        // A directory symlink needs Developer Mode or admin on Windows; a junction does not.
        private static async Task LinkOrInconclusive(string link, string target)
        {
            try
            {
                Directory.CreateSymbolicLink(link, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                if (!OperatingSystem.IsWindows())
                {
                    Assert.Inconclusive($"no symlink here: {ex.GetType().Name}");
                }

                var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var proc = System.Diagnostics.Process.Start(psi)!;
                await proc.WaitForExitAsync();
            }

            if (!Directory.Exists(link) || new DirectoryInfo(link).LinkTarget is null)
            {
                Assert.Inconclusive("neither a symlink nor a junction could be created here");
            }
        }
    }
}
