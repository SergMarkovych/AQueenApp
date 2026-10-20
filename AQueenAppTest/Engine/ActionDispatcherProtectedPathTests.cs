using System.Diagnostics;
using System.Text.Json;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Exceptions;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#818: no agent write tool may modify the working-dir aqueen-fixture.json, even
    // when a root .csproj makes ComputeEditableGlob return "**". Every spelling the
    // handlers would resolve to that file is denied; reading it stays allowed.
    [TestClass]
    public class ActionDispatcherProtectedPathTests
    {
        private const string OriginalMarker = """{"fixtureType":"none"}""";

        private readonly List<string> _links = [];
        private string _workingDir;
        private ActionDispatcher _sut;
        private ExecutionContract _contract;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-protected-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_workingDir, "src"));
            File.WriteAllText(Path.Combine(_workingDir, "App.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(_workingDir, "aqueen-fixture.json"), OriginalMarker);
            File.WriteAllText(Path.Combine(_workingDir, "src", "aqueen-fixture.json"), OriginalMarker);

            _sut = new ActionDispatcher(
            [
                new ListFilesHandler(),
                new ReadFileHandler(),
                new EditFileHandler(),
                new ReplaceInFileHandler(),
                new RunTestsHandler(),
            ]);
            _contract = new Planner().Plan("g", _workingDir, Ulid.New());
        }

        [TestCleanup]
        public void Cleanup()
        {
            foreach (var link in _links)
            {
                try { Directory.Delete(link); } catch (IOException) { }
            }

            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public void Plan_RootCsproj_EditableGlobIsEverything()
        {
            // Retrieve
            var editFile = _contract.AllowedActions.First(a => a.Kind == ActionKind.EditFile);

            // Capture
            var glob = ((PathGlobBound)editFile.Bounded[0]).Pattern;

            // Assert
            Assert.AreEqual("**", glob, "precondition: the bypass AB#818 closes needs a ** edit bound");
        }

        [TestMethod]
        [DataRow("aqueen-fixture.json")]
        [DataRow("AQUEEN-FIXTURE.JSON")]
        [DataRow("Aqueen-Fixture.Json")]
        [DataRow("./aqueen-fixture.json")]
        [DataRow(@".\aqueen-fixture.json")]
        [DataRow("aqueen-fixture.json.")]
        [DataRow("aqueen-fixture.json ")]
        [DataRow("aqueen-fixture.json::$DATA")]
        public async Task EditFile_FixtureMarker_Denied(string path)
        {
            // Retrieve
            var action = EditAction(path);

            // Capture
            var thrown = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => _sut.DispatchAsync(action, _contract, CancellationToken.None));

            // Assert
            Assert.AreEqual("protected-path", thrown.Rule);
            Assert.AreEqual(OriginalMarker, await File.ReadAllTextAsync(Path.Combine(_workingDir, "aqueen-fixture.json")));
        }

        [TestMethod]
        [DataRow("aqueen-fixture.json")]
        [DataRow("AQUEEN-FIXTURE.json")]
        public async Task ReplaceInFile_FixtureMarker_Denied(string path)
        {
            // Retrieve
            var action = new AgentAction(
                ActionKind.ReplaceInFile,
                Json(JsonSerializer.Serialize(new { path, oldString = "none", newString = "ambiguous-goal" })));

            // Capture
            var thrown = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => _sut.DispatchAsync(action, _contract, CancellationToken.None));

            // Assert
            Assert.AreEqual("protected-path", thrown.Rule);
            Assert.AreEqual(OriginalMarker, await File.ReadAllTextAsync(Path.Combine(_workingDir, "aqueen-fixture.json")));
        }

        [TestMethod]
        public async Task EditFile_ShortNameAlias_Denied()
        {
            // Retrieve
            var shortName = ShortNameOrInconclusive(Path.Combine(_workingDir, "aqueen-fixture.json"));
            var action = EditAction(shortName);

            // Capture
            var thrown = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => _sut.DispatchAsync(action, _contract, CancellationToken.None));

            // Assert
            Assert.AreEqual("protected-path", thrown.Rule);
        }

        [TestMethod]
        public async Task EditFile_ThroughJunctionBackToWorkingDir_Denied()
        {
            // Retrieve
            var link = Path.Combine(_workingDir, "src", "up");
            CreateDirectoryLinkOrInconclusive(link, _workingDir);
            var action = EditAction("src/up/aqueen-fixture.json");

            // Capture
            var thrown = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => _sut.DispatchAsync(action, _contract, CancellationToken.None));

            // Assert
            Assert.AreEqual("protected-path", thrown.Rule);
        }

        [TestMethod]
        public async Task EditFile_SameNameBelowRoot_Allowed()
        {
            // Retrieve
            var action = EditAction("src/aqueen-fixture.json");

            // Capture
            var result = await _sut.DispatchAsync(action, _contract, CancellationToken.None);

            // Assert
            Assert.AreEqual(ActionResultStatus.Ok, result.Status, result.Error);
        }

        [TestMethod]
        public async Task ReadFile_FixtureMarker_Allowed()
        {
            // Retrieve
            var action = new AgentAction(ActionKind.ReadFile, Json("""{"path":"aqueen-fixture.json"}"""));

            // Capture
            var result = await _sut.DispatchAsync(action, _contract, CancellationToken.None);

            // Assert
            Assert.AreEqual(ActionResultStatus.Ok, result.Status, result.Error);
        }

        private static AgentAction EditAction(string path)
            => new(
                ActionKind.EditFile,
                Json(JsonSerializer.Serialize(new { path, oldContent = OriginalMarker, newContent = """{"fixtureType":"ambiguous-goal"}""" })));

        private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement;

        // 8.3 names exist only where the volume generates them; Inconclusive otherwise.
        private static string ShortNameOrInconclusive(string fullPath)
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("8.3 short names are a Windows feature.");
            }

            var psi = new ProcessStartInfo("cmd.exe", $"/c for %I in (\"{fullPath}\") do @echo %~snxI")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            using var process = Process.Start(psi);
            var shortName = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            if (string.IsNullOrEmpty(shortName) || string.Equals(shortName, Path.GetFileName(fullPath), StringComparison.OrdinalIgnoreCase))
            {
                Assert.Inconclusive("this volume has no 8.3 short name for the fixture.");
            }

            return shortName;
        }

        // Symbolic links need Developer Mode/admin on Windows; a directory junction does
        // not, so fall back to `mklink /J` (as WorkingDirPolicyTests does). Inconclusive
        // (never a silent pass) when neither can be created here.
        private void CreateDirectoryLinkOrInconclusive(string link, string target)
        {
            _links.Add(link);
            try
            {
                Directory.CreateSymbolicLink(link, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                if (!OperatingSystem.IsWindows())
                {
                    Assert.Inconclusive($"symlink could not be created here: {ex.GetType().Name}");
                }

                var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var process = Process.Start(psi);
                process.WaitForExit();
            }

            if (new DirectoryInfo(link).LinkTarget is null)
            {
                Assert.Inconclusive("neither a symlink nor a junction could be created here.");
            }
        }
    }
}
