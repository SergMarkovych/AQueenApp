using System.Text.Json;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Exceptions;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class ActionDispatcherTests
    {
        private string _workingDir;
        private ActionDispatcher _sut;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-dispatcher-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_workingDir);
            Directory.CreateDirectory(Path.Combine(_workingDir, "src"));
            Directory.CreateDirectory(Path.Combine(_workingDir, "tests"));
            File.WriteAllText(Path.Combine(_workingDir, "src", "x.txt"), "original");
            File.WriteAllText(Path.Combine(_workingDir, "tests", "y.txt"), "should not be touched");

            _sut = new ActionDispatcher(
            [
                new ListFilesHandler(),
                new ReadFileHandler(),
                new EditFileHandler(),
                new ReplaceInFileHandler(),
                new CreateFileHandler(),
                new RunTestsHandler(),
            ]);
        }

        // Regression guard: every ActionKind must have a wire-name mapping in
        // ActionDispatcher.MatchesForbidden. The forbidden-action check runs on
        // every action, so a missing entry surfaces as an
        // ArgumentOutOfRangeException at dispatch time, not at startup. The
        // live run on 2026-05-15 hit exactly this when ListFiles was added but
        // the switch wasn't updated.
        [TestMethod]
        public async Task EveryActionKind_DispatchesWithoutWireNameLookupCrash()
        {
            var contract = ContractFactory.IdeContract(_workingDir);
            foreach (var kind in Enum.GetValues<ActionKind>())
            {
                if (!contract.AllowedActions.Any(a => a.Kind == kind))
                {
                    continue;
                }

                // AB#449: AskOwner is a control-plane action handled in the IdeAnt
                // loop via IRunInputAwaiter — it never reaches the dispatcher (no
                // IActionHandler is registered for it), so it is out of scope for
                // this dispatcher-level wire-name regression guard.
                if (kind == ActionKind.AskOwner)
                {
                    continue;
                }

                // Build minimal valid input per kind so the schema check passes.
                var input = kind switch
                {
                    ActionKind.ListFiles => Json("""{"path":"."}"""),
                    ActionKind.ReadFile  => Json("""{"path":"src/x.txt"}"""),
                    ActionKind.EditFile  => Json("""{"path":"src/x.txt","oldContent":"original","newContent":"original"}"""),
                    ActionKind.ReplaceInFile => Json("""{"path":"src/x.txt","oldString":"original","newString":"changed"}"""),
                    ActionKind.CreateFile => Json("""{"path":"src/created.txt","content":"new"}"""),
                    ActionKind.RunTests  => Json("""{}"""),
                    _ => throw new InvalidOperationException($"test needs an input shape for {kind}."),
                };

                var action = new AgentAction(kind, input);
                // Must not throw ArgumentOutOfRangeException during forbidden-action match.
                _ = await _sut.DispatchAsync(action, contract, CancellationToken.None).ConfigureAwait(false);
            }
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
        }

        private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement;

        [TestMethod]
        public async Task ReadFile_HappyPath_ReturnsContentAndBytes()
        {
            var contract = ContractFactory.IdeContract(_workingDir);
            var action = new AgentAction(ActionKind.ReadFile, Json("""{"path":"src/x.txt"}"""));

            var result = await _sut.DispatchAsync(action, contract, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(ActionResultStatus.Ok, result.Status);
            Assert.AreEqual("original", result.Output.GetProperty("content").GetString());
            Assert.AreEqual(8, result.Output.GetProperty("bytesRead").GetInt32());
        }

        [TestMethod]
        public async Task EditFile_HappyPath_WritesNewContent()
        {
            var contract = ContractFactory.IdeContract(_workingDir);
            var action = new AgentAction(ActionKind.EditFile,
                Json("""{"path":"src/x.txt","oldContent":"original","newContent":"patched"}"""));

            var result = await _sut.DispatchAsync(action, contract, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(ActionResultStatus.Ok, result.Status);
            var written = await File.ReadAllTextAsync(Path.Combine(_workingDir, "src", "x.txt")).ConfigureAwait(false);
            Assert.AreEqual("patched", written);
        }

        [TestMethod]
        public async Task EditFile_CasMismatch_ReturnsErrorWithoutWriting()
        {
            var contract = ContractFactory.IdeContract(_workingDir);
            var action = new AgentAction(ActionKind.EditFile,
                Json("""{"path":"src/x.txt","oldContent":"stale","newContent":"patched"}"""));

            var result = await _sut.DispatchAsync(action, contract, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(ActionResultStatus.Error, result.Status);
            StringAssert.Contains(result.Error, "oldContent");
            var unchanged = await File.ReadAllTextAsync(Path.Combine(_workingDir, "src", "x.txt")).ConfigureAwait(false);
            Assert.AreEqual("original", unchanged);
        }

        [TestMethod]
        public async Task EditFile_UnderTests_RejectedByForbiddenPattern_AfterBoundLoosened()
        {
            // To exercise the forbidden gate (step 4) in isolation we loosen the
            // bound to "**" so the path-glob check (step 3) passes — otherwise the
            // bound fires first per spec §10.1's mandatory check order.
            var baseContract = ContractFactory.IdeContract(_workingDir);
            var loosened = baseContract with
            {
                AllowedActions =
                [
                    baseContract.AllowedActions[0],
                    new ActionDescriptor(
                        ActionKind.EditFile,
                        baseContract.AllowedActions[1].Schema,
                        [new PathGlobBound("**")]),
                    baseContract.AllowedActions[2],
                ],
            };

            var action = new AgentAction(ActionKind.EditFile,
                Json("""{"path":"tests/y.txt","oldContent":"should not be touched","newContent":"hi"}"""));

            var ex = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => _sut.DispatchAsync(action, loosened, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual("forbidden-action", ex.Rule);
            var untouched = await File.ReadAllTextAsync(Path.Combine(_workingDir, "tests", "y.txt")).ConfigureAwait(false);
            Assert.AreEqual("should not be touched", untouched);
        }

        [TestMethod]
        public async Task ReplaceInFile_UnderTests_RejectedByForbiddenPattern_AfterBoundLoosened()
        {
            // Mirrors the edit_file case: with the bound loosened to "**" (as fixture
            // runs do via ComputeEditableGlob), only the forbidden gate stands between
            // replace_in_file and tests/**.
            var baseContract = ContractFactory.IdeContract(_workingDir);
            var loosened = baseContract with
            {
                AllowedActions =
                [
                    .. baseContract.AllowedActions.Select(a => a.Kind == ActionKind.ReplaceInFile
                        ? a with { Bounded = [new PathGlobBound("**")] }
                        : a),
                ],
            };

            var action = new AgentAction(ActionKind.ReplaceInFile,
                Json("""{"path":"tests/y.txt","oldString":"should not be touched","newString":"hi"}"""));

            var ex = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => _sut.DispatchAsync(action, loosened, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual("forbidden-action", ex.Rule);
            StringAssert.Contains(ex.Message, "replace_in_file forbidden under tests/**");
            var untouched = await File.ReadAllTextAsync(Path.Combine(_workingDir, "tests", "y.txt")).ConfigureAwait(false);
            Assert.AreEqual("should not be touched", untouched);
        }

        [TestMethod]
        public async Task EditFile_UnderTests_RejectedByBoundBeforeForbidden_PerSpecOrder()
        {
            // With the standard contract (edit_file bounded to src/**), an edit
            // under tests/** hits the bound check (step 3) first and never reaches
            // the forbidden check (step 4). Verifies the spec §10.1 ordering.
            var contract = ContractFactory.IdeContract(_workingDir);
            var action = new AgentAction(ActionKind.EditFile,
                Json("""{"path":"tests/y.txt","oldContent":"should not be touched","newContent":"hi"}"""));

            var ex = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => _sut.DispatchAsync(action, contract, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual("bound-path-glob", ex.Rule);
        }

        [TestMethod]
        public async Task EditFile_OutsideAllowedGlob_RejectedByPathBound()
        {
            var contract = ContractFactory.IdeContract(_workingDir);
            // edit_file is bounded to src/** only.
            var action = new AgentAction(ActionKind.EditFile,
                Json("""{"path":"other/z.txt","oldContent":"","newContent":"hi"}"""));

            var ex = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => _sut.DispatchAsync(action, contract, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual("bound-path-glob", ex.Rule);
        }

        [TestMethod]
        public async Task PathTraversal_Rejected()
        {
            var contract = ContractFactory.IdeContract(_workingDir);
            var action = new AgentAction(ActionKind.ReadFile,
                Json("""{"path":"src/../../etc/passwd"}"""));

            var ex = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => _sut.DispatchAsync(action, contract, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual("bound-path-traversal", ex.Rule);
        }

        [TestMethod]
        public async Task FilenameContainingDotDot_PassesTraversalGuard()
        {
            // ".." is part of the FILENAME here, not a traversal segment — it must NOT
            // be rejected as bound-path-traversal (the old substring check wrongly did).
            var dir = Path.Combine(_workingDir, "src");
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "lib..v2.cs"), "ok").ConfigureAwait(false);

            var contract = ContractFactory.IdeContract(_workingDir);
            var action = new AgentAction(ActionKind.ReadFile, Json("""{"path":"src/lib..v2.cs"}"""));

            // Guard passes -> handler reads the file. Pre-fix this threw bound-path-traversal.
            var result = await _sut.DispatchAsync(action, contract, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(ActionResultStatus.Ok, result.Status);
        }

        [TestMethod]
        public async Task RootedPath_Rejected()
        {
            var contract = ContractFactory.IdeContract(_workingDir);
            var action = new AgentAction(ActionKind.ReadFile,
                Json("""{"path":"C:/Windows/notepad.exe"}"""));

            var ex = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => _sut.DispatchAsync(action, contract, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual("bound-path-rooted", ex.Rule);
        }

        [TestMethod]
        public async Task SchemaViolation_MissingRequiredProperty_Rejected()
        {
            var contract = ContractFactory.IdeContract(_workingDir);
            var action = new AgentAction(ActionKind.EditFile,
                Json("""{"path":"src/x.txt","oldContent":"original"}"""));  // newContent missing

            var ex = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => _sut.DispatchAsync(action, contract, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual("input-schema", ex.Rule);
            StringAssert.Contains(ex.Message, "newContent");
        }

        [TestMethod]
        public async Task NotInAllowedActions_Rejected()
        {
            // A contract where read_file is NOT allowed.
            var contract = ContractFactory.IdeContract(_workingDir) with
            {
                AllowedActions = [],
            };
            var action = new AgentAction(ActionKind.ReadFile, Json("""{"path":"src/x.txt"}"""));

            var ex = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => _sut.DispatchAsync(action, contract, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual("allowed-action", ex.Rule);
        }
    }
}
