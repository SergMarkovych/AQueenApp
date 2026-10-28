using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.Mocks;
using AQueen.Tests.Types;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#867: create_file is at least as risky as the edit tools, so a gate that
    // names edit_file or replace_in_file gates create_file too: the owner approval
    // gate (ApprovalOptions) and the contract's human-gate policy (Rule of Two).
    [TestClass]
    public class CreateFileApprovalTests
    {
        private string _workingDir;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-create-gate-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_workingDir, "src"));
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-runs-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        [DataRow(ActionKind.EditFile)]
        [DataRow(ActionKind.ReplaceInFile)]
        [DataRow(ActionKind.CreateFile)]
        public void IsGated_CreateFile_WhenAnEditToolOrItselfIsListed(ActionKind listed)
            => Assert.IsTrue(ApprovalGating.IsGated([listed], ActionKind.CreateFile));

        [TestMethod]
        [DataRow(ActionKind.RunTests)]
        [DataRow(ActionKind.ReadFile)]
        [DataRow(ActionKind.AskOwner)]
        public void IsGated_CreateFile_NotWhenOnlyOtherKindsAreListed(ActionKind listed)
            => Assert.IsFalse(ApprovalGating.IsGated([listed], ActionKind.CreateFile));

        [TestMethod]
        public void IsGated_EmptyList_GatesNothing()
            => Assert.IsFalse(Enum.GetValues<ActionKind>().Any(k => ApprovalGating.IsGated([], k)));

        // Only create_file inherits a gate; listing create_file does not gate the edit tools.
        [TestMethod]
        public void IsGated_ListingCreateFile_DoesNotGateEditFile()
            => Assert.IsFalse(ApprovalGating.IsGated([ActionKind.CreateFile], ActionKind.EditFile));

        [TestMethod]
        public void Effective_EditFileListed_IncludesCreateFile()
            => CollectionAssert.AreEquivalent(
                new[] { ActionKind.EditFile, ActionKind.CreateFile },
                ApprovalGating.Effective([ActionKind.EditFile]).ToArray());

        [TestMethod]
        public async Task EditFileGated_CreateFileDenied_IsNotDispatched_AndRecorded()
        {
            var gate = new RecordingGate(ApprovalDecision.Deny("approval_denied"));
            var ant = BuildAnt(gate, ActionKind.EditFile);

            var result = await ant.RunAsync(Contract(), null, CancellationToken.None);

            Assert.AreEqual(1, gate.Kinds.Count, "the gate must be asked about the create");
            Assert.AreEqual(ActionKind.CreateFile, gate.Kinds[0]);
            Assert.IsFalse(File.Exists(Path.Combine(_workingDir, "src", "New.cs")), "a denied create must not run");
            var denial = result.Ledger.Single(e => e.ActorId == "approval-gate");
            Assert.AreEqual(ActionKind.CreateFile, denial.ChosenAction.Kind);
            Assert.AreEqual(OutcomeResult.Failure, result.Result);
        }

        [TestMethod]
        public async Task EditFileGated_CreateFileApproved_IsDispatched()
        {
            var gate = new RecordingGate(ApprovalDecision.Allow("approved"));
            var ant = BuildAnt(gate, ActionKind.EditFile);

            await ant.RunAsync(Contract(), null, CancellationToken.None);

            CollectionAssert.AreEqual(new[] { ActionKind.CreateFile }, gate.Kinds.ToArray());
            Assert.AreEqual("class New { }", await File.ReadAllTextAsync(Path.Combine(_workingDir, "src", "New.cs")));
        }

        [TestMethod]
        public async Task OnlyRunTestsGated_CreateFile_IsNotAsked()
        {
            var gate = new RecordingGate(ApprovalDecision.Deny("should not be asked"));
            var ant = BuildAnt(gate, ActionKind.RunTests);

            await ant.RunAsync(Contract(), null, CancellationToken.None);

            Assert.AreEqual(0, gate.Kinds.Count);
            Assert.IsTrue(File.Exists(Path.Combine(_workingDir, "src", "New.cs")));
        }

        // A contract whose human gate covers every state-changing kind except create_file
        // (but does cover edit_file) still gates every write, so Rule of Two holds.
        [TestMethod]
        public void RuleOfTwo_EditFileGated_CoversCreateFile()
        {
            var table = RuleOfTwoTests.TripleGrantTable();
            var contract = ContractFactory.IdeContract(_workingDir);
            var gatedExceptCreate = contract.AllowedActions
                .Where(a => RuleOfTwo.IsStateChanging(a, table) && a.Kind != ActionKind.CreateFile)
                .Select(a => a.Kind)
                .ToList();
            CollectionAssert.Contains(gatedExceptCreate, ActionKind.EditFile);

            var violated = RuleOfTwo.IsViolated(contract with { HumanGatePolicy = new HumanGatePolicy(gatedExceptCreate) }, table, out var detail);

            Assert.IsFalse(violated, detail);
        }

        [TestMethod]
        public void RuleOfTwo_NoEditToolGated_CreateFileIsUngated()
        {
            var table = RuleOfTwoTests.TripleGrantTable();
            var contract = ContractFactory.IdeContract(_workingDir);
            var gated = contract.AllowedActions
                .Where(a => RuleOfTwo.IsStateChanging(a, table)
                    && a.Kind is not (ActionKind.CreateFile or ActionKind.EditFile or ActionKind.ReplaceInFile))
                .Select(a => a.Kind)
                .ToList();

            var violated = RuleOfTwo.IsViolated(contract with { HumanGatePolicy = new HumanGatePolicy(gated) }, table, out var detail);

            Assert.IsTrue(violated);
            StringAssert.Contains(detail, "CreateFile");
        }

        private ExecutionContract Contract()
        {
            var contract = ContractFactory.IdeContract(_workingDir);
            return contract with
            {
                Environment = contract.Environment with { TestCommand = "dotnet --version" },
                MaxSteps = 3,
            };
        }

        private IdeAnt BuildAnt(IApprovalGate gate, params ActionKind[] gatedKinds)
            => new(
                new FakeModelGateway(CreateThenStop),
                new ActionDispatcher([new ReadFileHandler(), new EditFileHandler(), new CreateFileHandler(), new RunTestsHandler()]),
                new RunStore(_runsRoot),
                TimeProvider.System,
                gate,
                new ApprovalOptions { RequireApprovalForActionKinds = [.. gatedKinds] });

        private static ModelResponse CreateThenStop(ModelRequest request)
        {
            var priorToolCalls = request.Messages
                .Where(m => m.Role == MessageRole.Assistant)
                .SelectMany(m => m.Content)
                .OfType<ToolUseBlock>()
                .Count();
            if (priorToolCalls > 0)
            {
                return Response([new TextBlock("Done.")], StopReason.EndTurn);
            }

            var input = new JsonObject { ["path"] = "src/New.cs", ["content"] = "class New { }" };
            return Response(
                [new TextBlock("Adding."), new ToolUseBlock("c1", "create_file", JsonSerializer.SerializeToElement(input))],
                StopReason.ToolUse);
        }

        private static ModelResponse Response(IReadOnlyList<ContentBlock> content, StopReason stopReason)
            => new(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content: content,
                StopReason: stopReason,
                Usage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0.000000")),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);

        private sealed class RecordingGate(ApprovalDecision decision) : IApprovalGate
        {
            public List<ActionKind> Kinds { get; } = [];

            public Task<ApprovalDecision> RequestAsync(AgentAction action, ExecutionContract contract, CancellationToken ct)
            {
                Kinds.Add(action.Kind);
                return Task.FromResult(decision);
            }
        }
    }
}
