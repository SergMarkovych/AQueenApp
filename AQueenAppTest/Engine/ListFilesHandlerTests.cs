using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Runtime;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ListFilesHandler reads from real disk. We materialize a temp directory
    // with a known structure (mixing files, subdirs, and excluded build dirs),
    // then assert the handler returns sorted entries with the right kinds and
    // omits the filtered directories.
    [TestClass]
    public class ListFilesHandlerTests
    {
        private string _workingDir;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-listfiles-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_workingDir);
            Directory.CreateDirectory(Path.Combine(_workingDir, "src"));
            Directory.CreateDirectory(Path.Combine(_workingDir, "tests"));
            Directory.CreateDirectory(Path.Combine(_workingDir, "bin"));
            Directory.CreateDirectory(Path.Combine(_workingDir, "obj"));
            Directory.CreateDirectory(Path.Combine(_workingDir, ".git"));
            File.WriteAllText(Path.Combine(_workingDir, "src", "Calculator.cs"), "// stub");
            File.WriteAllText(Path.Combine(_workingDir, "tests", "CalculatorTests.cs"), "// stub");
            File.WriteAllText(Path.Combine(_workingDir, "README.md"), "# stub");
            File.WriteAllText(Path.Combine(_workingDir, "Project.csproj"), "<Project/>");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_workingDir + "-evil", recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task ListFiles_RootPath_ListsAllEntries_AndFiltersBuildDirs()
        {
            var handler = new ListFilesHandler();
            var contract = ContractFactory.IdeContract(_workingDir);

            var result = await handler.ExecuteAsync(EmptyInput(), contract, CancellationToken.None).ConfigureAwait(false);

            Assert.IsTrue(result.Ok, $"handler reported error: {result.Error}");
            using var doc = JsonDocument.Parse(result.Output.GetRawText());
            var root = doc.RootElement;

            Assert.AreEqual(".", root.GetProperty("path").GetString());
            Assert.IsFalse(root.GetProperty("truncated").GetBoolean());

            var names = root.GetProperty("entries").EnumerateArray()
                .Select(e => e.GetProperty("name").GetString())
                .ToList();

            // Real content directories surface, build/cache directories don't.
            CollectionAssert.Contains(names, "src");
            CollectionAssert.Contains(names, "tests");
            CollectionAssert.Contains(names, "README.md");
            CollectionAssert.Contains(names, "Project.csproj");
            CollectionAssert.DoesNotContain(names, "bin");
            CollectionAssert.DoesNotContain(names, "obj");
            CollectionAssert.DoesNotContain(names, ".git");
        }

        [TestMethod]
        public async Task ListFiles_DirectoriesAreSortedBeforeFiles()
        {
            var handler = new ListFilesHandler();
            var contract = ContractFactory.IdeContract(_workingDir);

            var result = await handler.ExecuteAsync(EmptyInput(), contract, CancellationToken.None).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(result.Output.GetRawText());
            var entries = doc.RootElement.GetProperty("entries").EnumerateArray().ToList();

            var kinds = entries.Select(e => e.GetProperty("kind").GetString()).ToList();
            // Once we hit the first "file", every following entry should also be a "file".
            var firstFileIdx = kinds.IndexOf("file");
            Assert.IsTrue(firstFileIdx > 0, "Expected at least one directory before files.");
            for (var i = firstFileIdx; i < kinds.Count; i++)
            {
                Assert.AreEqual("file", kinds[i], $"Entry {i} is not a file: groups out of order.");
            }
        }

        [TestMethod]
        public async Task ListFiles_NestedPath_ReturnsOnlyThatDirectory()
        {
            var handler = new ListFilesHandler();
            var contract = ContractFactory.IdeContract(_workingDir);

            var input = JsonSerializer.SerializeToElement(new JsonObject { ["path"] = "src" });
            var result = await handler.ExecuteAsync(input, contract, CancellationToken.None).ConfigureAwait(false);

            Assert.IsTrue(result.Ok, $"handler reported error: {result.Error}");
            using var doc = JsonDocument.Parse(result.Output.GetRawText());
            var names = doc.RootElement.GetProperty("entries").EnumerateArray()
                .Select(e => e.GetProperty("name").GetString())
                .ToList();

            CollectionAssert.AreEquivalent(new[] { "Calculator.cs" }, names);
        }

        [TestMethod]
        public async Task ListFiles_NonexistentPath_ReturnsErrorResult()
        {
            var handler = new ListFilesHandler();
            var contract = ContractFactory.IdeContract(_workingDir);

            var input = JsonSerializer.SerializeToElement(new JsonObject { ["path"] = "does-not-exist" });
            var result = await handler.ExecuteAsync(input, contract, CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(result.Ok);
            Assert.IsNotNull(result.Error);
            StringAssert.Contains(result.Error, "directory not found");
        }

        [TestMethod]
        public async Task SiblingPrefixPath_RejectedAsEscape()
        {
            // Defense-in-depth: the handler's own guard must reject a path resolving to a
            // SIBLING dir that shares a name-prefix ("...-evil"), independent of the
            // dispatcher's '..' guard. Pre-fix StartsWith(root) wrongly let this through.
            var evil = _workingDir + "-evil";
            Directory.CreateDirectory(evil);

            var handler = new ListFilesHandler();
            var contract = ContractFactory.IdeContract(_workingDir);

            var siblingName = Path.GetFileName(_workingDir) + "-evil";
            var input = JsonSerializer.SerializeToElement(new JsonObject { ["path"] = $"../{siblingName}" });
            var result = await handler.ExecuteAsync(input, contract, CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(result.Ok, "a path escaping workingDir to a sibling-prefix dir must be rejected");
            StringAssert.Contains(result.Error, "escaped");
        }

        private static JsonElement EmptyInput() => JsonDocument.Parse("{}").RootElement;
    }
}
