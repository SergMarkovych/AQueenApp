using System.Text.Json;
using AQueen.App.Engine.Deliberation;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ADR-0023 D2/D3: effective = max(declared, compiler raise, floor, scorecard demotion);
    // only effective Low selects Light.
    [TestClass]
    public class GovernanceLaneResolverTests
    {
        private static readonly JsonElement EmptySchema = JsonDocument.Parse("{}").RootElement;

        private string _workingDir;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-lane-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_workingDir);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try
            {
                Directory.Delete(_workingDir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }

        [TestMethod]
        public void Resolve_PlannerContract_NoHint_IsMediumOnFull()
        {
            // Arrange
            var contract = PlannerContract();

            // Act
            var decision = GovernanceLaneResolver.Resolve(contract, LaneInputs.None);

            // Assert
            Assert.AreEqual(RiskClass.Medium, decision.EffectiveRiskClass);
            Assert.AreEqual(GovernanceLane.Full, decision.Lane);
            Assert.AreEqual(RiskClass.Low, decision.Floor, "the planner's contract carries no floor marker");
            Assert.AreEqual(0, decision.FloorRules.Count);
        }

        [TestMethod]
        public void Resolve_DefaultRiskContract_NoHint_IsNotLight()
        {
            // Arrange
            var contract = PlannerContract() with { RiskClass = default };

            // Act
            var decision = GovernanceLaneResolver.Resolve(contract, LaneInputs.None);

            // Assert
            Assert.AreEqual(RiskClass.Low, contract.RiskClass, "precondition: the record default is Low");
            Assert.AreEqual(RiskClass.Medium, decision.EffectiveRiskClass, "the fail-open Low default is never read as declared Low");
            Assert.AreEqual(GovernanceLane.Full, decision.Lane);
        }

        [TestMethod]
        public void Resolve_DefaultRiskContract_LowHint_ClearFloor_IsLight()
        {
            // Arrange
            var contract = PlannerContract() with { RiskClass = default };

            // Act
            var decision = GovernanceLaneResolver.Resolve(contract, new LaneInputs(OwnerHint: RiskClass.Low));

            // Assert
            Assert.AreEqual(RiskClass.Low, decision.EffectiveRiskClass);
            Assert.AreEqual(GovernanceLane.Light, decision.Lane);
        }

        [TestMethod]
        [DataRow("action-surface", RiskFloorRule.ActionSurface, RiskClass.High)]
        [DataRow("write-absolute", RiskFloorRule.WriteScope, RiskClass.High)]
        [DataRow("write-rooted", RiskFloorRule.WriteScope, RiskClass.High)]
        [DataRow("write-parent", RiskFloorRule.WriteScope, RiskClass.High)]
        [DataRow("write-unbounded", RiskFloorRule.WriteScope, RiskClass.High)]
        [DataRow("write-command-bound", RiskFloorRule.WriteScope, RiskClass.High)]
        [DataRow("write-labelled-read", RiskFloorRule.WriteScope, RiskClass.High)]
        [DataRow("run-tests-unbounded", RiskFloorRule.WriteScope, RiskClass.High)]
        [DataRow("run-tests-path-bound", RiskFloorRule.WriteScope, RiskClass.High)]
        [DataRow("idempotency", RiskFloorRule.NonIdempotentEffects, RiskClass.High)]
        [DataRow("human-gate", RiskFloorRule.HumanGate, RiskClass.Medium)]
        [DataRow("consequence-irreversible", RiskFloorRule.ConsequenceOfLoss, RiskClass.High)]
        [DataRow("consequence-undeclared", RiskFloorRule.ConsequenceOfLoss, RiskClass.High)]
        [DataRow("prose-only-criterion", RiskFloorRule.NotMachineCheckable, RiskClass.Medium)]
        [DataRow("no-criteria", RiskFloorRule.NotMachineCheckable, RiskClass.Medium)]
        public void Resolve_FloorMarker_LowHint_StaysOnFull(string marker, RiskFloorRule rule, RiskClass floor)
        {
            // Arrange
            var contract = WithMarker(PlannerContract(), marker);

            // Act
            var decision = GovernanceLaneResolver.Resolve(contract, new LaneInputs(OwnerHint: RiskClass.Low));

            // Assert
            CollectionAssert.AreEqual(new[] { rule }, decision.FloorRules.ToArray(), marker);
            Assert.AreEqual(floor, decision.Floor, marker);
            Assert.AreEqual(floor, decision.EffectiveRiskClass, "the hint cannot lower the floor");
            Assert.AreEqual(GovernanceLane.Full, decision.Lane, marker);
        }

        [TestMethod]
        [DataRow("none")]
        [DataRow("recoverable")]
        public void Resolve_ReversibleConsequenceOfLoss_FiresNoRule(string consequence)
        {
            // Arrange
            var contract = PlannerContract() with { CheckpointPolicy = new CheckpointPolicy(consequence) };

            // Act
            var decision = GovernanceLaneResolver.Resolve(contract, new LaneInputs(OwnerHint: RiskClass.Low));

            // Assert
            Assert.AreEqual(0, decision.FloorRules.Count);
            Assert.AreEqual(GovernanceLane.Light, decision.Lane);
        }

        [TestMethod]
        public void Resolve_SeveralMarkers_RecordsEveryRule_AndTakesTheHighest()
        {
            // Arrange
            var contract = WithMarker(WithMarker(PlannerContract(), "human-gate"), "idempotency");

            // Act
            var decision = GovernanceLaneResolver.Resolve(contract, LaneInputs.None);

            // Assert
            CollectionAssert.AreEqual(
                new[] { RiskFloorRule.NonIdempotentEffects, RiskFloorRule.HumanGate }, decision.FloorRules.ToArray());
            Assert.AreEqual(RiskClass.High, decision.EffectiveRiskClass);
        }

        [TestMethod]
        [DataRow(RiskClass.Low, RiskClass.Low)]
        [DataRow(RiskClass.Medium, RiskClass.Medium)]
        [DataRow(RiskClass.High, RiskClass.High)]
        [DataRow(RiskClass.Blocked, RiskClass.Blocked)]
        public void Resolve_CompilerRaise_RaisesOnly(RiskClass raise, RiskClass expected)
            => AssertRaisesOnly(new LaneInputs(OwnerHint: RiskClass.Low, CompilerRaise: raise), expected);

        [TestMethod]
        [DataRow(RiskClass.Low, RiskClass.Low)]
        [DataRow(RiskClass.Medium, RiskClass.Medium)]
        [DataRow(RiskClass.High, RiskClass.High)]
        [DataRow(RiskClass.Blocked, RiskClass.Blocked)]
        public void Resolve_ScorecardDemotion_RaisesOnly(RiskClass demotion, RiskClass expected)
            => AssertRaisesOnly(new LaneInputs(OwnerHint: RiskClass.Low, ScorecardDemotion: demotion), expected);

        [TestMethod]
        [DataRow(RiskClass.Low, RiskClass.Low)]
        [DataRow(RiskClass.Medium, RiskClass.Medium)]
        [DataRow(RiskClass.High, RiskClass.High)]
        [DataRow(RiskClass.Blocked, RiskClass.Blocked)]
        public void Resolve_OwnerHint_SetsDeclared(RiskClass hint, RiskClass expected)
            => AssertRaisesOnly(new LaneInputs(OwnerHint: hint), expected);

        [TestMethod]
        [DataRow(RiskClass.High)]
        [DataRow(RiskClass.Blocked)]
        public void Resolve_ProducerRaise_IsNotLoweredByTheHint(RiskClass producer)
        {
            // Arrange
            var contract = PlannerContract() with { RiskClass = producer };

            // Act
            var decision = GovernanceLaneResolver.Resolve(contract, new LaneInputs(OwnerHint: RiskClass.Low));

            // Assert
            Assert.AreEqual(producer, decision.EffectiveRiskClass);
            Assert.AreEqual(GovernanceLane.Full, decision.Lane);
        }

        [TestMethod]
        public void Resolve_LowRaiseAndDemotion_WithoutHint_StayMedium()
        {
            // Arrange
            var contract = PlannerContract();

            // Act
            var decision = GovernanceLaneResolver.Resolve(
                contract, new LaneInputs(CompilerRaise: RiskClass.Low, ScorecardDemotion: RiskClass.Low));

            // Assert
            Assert.AreEqual(RiskClass.Medium, decision.EffectiveRiskClass, "only the owner hint can declare below Medium");
            Assert.AreEqual(GovernanceLane.Full, decision.Lane);
        }

        [TestMethod]
        public void Resolve_InputsCannotLowerAFloor()
        {
            // Arrange
            var contract = WithMarker(PlannerContract(), "idempotency");

            // Act
            var decision = GovernanceLaneResolver.Resolve(
                contract, new LaneInputs(RiskClass.Low, RiskClass.Low, RiskClass.Low));

            // Assert
            Assert.AreEqual(RiskClass.High, decision.EffectiveRiskClass);
            Assert.AreEqual(GovernanceLane.Full, decision.Lane);
        }

        [TestMethod]
        public void Resolve_UndefinedInputValues_FailClosedToHigh()
        {
            // Arrange
            var contract = PlannerContract() with { RiskClass = (RiskClass)42 };

            // Act
            var decision = GovernanceLaneResolver.Resolve(contract, new LaneInputs(OwnerHint: (RiskClass)99));

            // Assert
            Assert.AreEqual(RiskClass.High, decision.EffectiveRiskClass);
            Assert.AreEqual(GovernanceLane.Full, decision.Lane);
        }

        [TestMethod]
        public void Resolve_IsDeterministic()
        {
            // Arrange
            var contract = WithMarker(PlannerContract(), "human-gate");
            var inputs = new LaneInputs(OwnerHint: RiskClass.Low);

            // Act
            var first = GovernanceLaneResolver.Resolve(contract, inputs);
            var second = GovernanceLaneResolver.Resolve(contract, inputs);

            // Assert
            Assert.AreEqual(first.Lane, second.Lane);
            Assert.AreEqual(first.EffectiveRiskClass, second.EffectiveRiskClass);
            Assert.AreEqual(first.Floor, second.Floor);
            CollectionAssert.AreEqual(first.FloorRules.ToArray(), second.FloorRules.ToArray());
        }

        // ADR-0023 Phase 2: the executed lane. Light needs the switch on AND a Low effective class.
        [TestMethod]
        public void Executed_SwitchOn_LowHint_ClearFloor_IsLight()
        {
            // Arrange
            var decision = GovernanceLaneResolver.Resolve(PlannerContract(), new LaneInputs(OwnerHint: RiskClass.Low));

            // Act
            var executed = GovernanceLaneResolver.Executed(decision, lightLaneEnabled: true);

            // Assert
            Assert.AreEqual(GovernanceLane.Light, executed);
        }

        // ADR-0023 owner decision 2026-10-27: the owner hint is the only route to Low. With no Low
        // hint, no producer class and no other input executes Light, so every Light run is
        // hint-only Low and is audited at 100%.
        [TestMethod]
        [DataRow(null)]
        [DataRow(RiskClass.Low)]
        [DataRow(RiskClass.Medium)]
        [DataRow(RiskClass.High)]
        public void Executed_SwitchOn_NoLowHint_NoOtherInputReachesLight(RiskClass? producer)
        {
            // Arrange
            var contract = producer is { } value ? PlannerContract() with { RiskClass = value } : PlannerContract() with { RiskClass = default };
            var otherInputs = new[]
            {
                LaneInputs.None,
                new LaneInputs(CompilerRaise: RiskClass.Low),
                new LaneInputs(ScorecardDemotion: RiskClass.Low),
                new LaneInputs(CompilerRaise: RiskClass.Low, ScorecardDemotion: RiskClass.Low),
            };
            RiskClass?[] hints = [null, RiskClass.Medium, RiskClass.High];

            // Act
            var executed = hints
                .SelectMany(hint => otherInputs.Select(inputs => inputs with { OwnerHint = hint }))
                .Select(inputs => GovernanceLaneResolver.Executed(GovernanceLaneResolver.Resolve(contract, inputs), lightLaneEnabled: true))
                .ToList();

            // Assert
            Assert.IsTrue(executed.All(lane => lane == GovernanceLane.Full), $"producer {producer}: only a Low owner hint executes Light");
        }

        [TestMethod]
        [DataRow("none")]
        [DataRow("medium")]
        [DataRow("high")]
        public void Executed_SwitchOn_NotLowRisk_IsFull(string hintName)
        {
            // Arrange
            RiskClass? hint = hintName == "none" ? null : Enum.Parse<RiskClass>(hintName, ignoreCase: true);
            var decision = GovernanceLaneResolver.Resolve(PlannerContract(), new LaneInputs(OwnerHint: hint));

            // Act
            var executed = GovernanceLaneResolver.Executed(decision, lightLaneEnabled: true);

            // Assert
            Assert.AreNotEqual(RiskClass.Low, decision.EffectiveRiskClass, "precondition");
            Assert.AreEqual(GovernanceLane.Full, executed, hintName);
        }

        [TestMethod]
        [DataRow("none")]
        [DataRow("low")]
        [DataRow("medium")]
        [DataRow("high")]
        public void Executed_SwitchOff_IsFullForEveryHint(string hintName)
        {
            // Arrange
            RiskClass? hint = hintName == "none" ? null : Enum.Parse<RiskClass>(hintName, ignoreCase: true);
            var decision = GovernanceLaneResolver.Resolve(PlannerContract(), new LaneInputs(OwnerHint: hint));

            // Act
            var executed = GovernanceLaneResolver.Executed(decision, lightLaneEnabled: false);

            // Assert
            Assert.AreEqual(GovernanceLane.Full, executed, hintName);
        }

        // ADR-0023 D5 layer 1 / S5: a mis-labelled task (owner hint Low) carrying any F1-F6
        // marker never executes Light, even with the switch on.
        [TestMethod]
        [DataRow("action-surface")]
        [DataRow("write-absolute")]
        [DataRow("write-rooted")]
        [DataRow("write-parent")]
        [DataRow("write-unbounded")]
        [DataRow("write-command-bound")]
        [DataRow("write-labelled-read")]
        [DataRow("run-tests-unbounded")]
        [DataRow("run-tests-path-bound")]
        [DataRow("idempotency")]
        [DataRow("human-gate")]
        [DataRow("consequence-irreversible")]
        [DataRow("consequence-undeclared")]
        [DataRow("prose-only-criterion")]
        [DataRow("no-criteria")]
        public void Executed_SwitchOn_MislabelledFloorMarker_IsFull(string marker)
        {
            // Arrange
            var contract = WithMarker(PlannerContract(), marker) with { RiskClass = RiskClass.Low };
            var decision = GovernanceLaneResolver.Resolve(contract, new LaneInputs(OwnerHint: RiskClass.Low));

            // Act
            var executed = GovernanceLaneResolver.Executed(decision, lightLaneEnabled: true);

            // Assert
            Assert.AreEqual(GovernanceLane.Full, executed, marker);
        }

        [TestMethod]
        [DataRow(RiskClass.Medium, RiskClass.Low)]
        [DataRow(RiskClass.High, RiskClass.Low)]
        [DataRow(RiskClass.Low, RiskClass.High)]
        public void Executed_SwitchOn_LightDecisionThatDisagreesWithItsRisk_IsFull(RiskClass effective, RiskClass floor)
        {
            // Arrange
            var decision = new LaneDecision(GovernanceLane.Light, effective, floor, []);

            // Act
            var executed = GovernanceLaneResolver.Executed(decision, lightLaneEnabled: true);

            // Assert
            Assert.AreEqual(GovernanceLane.Full, executed);
        }

        private void AssertRaisesOnly(LaneInputs inputs, RiskClass expected)
        {
            // Act
            var clean = GovernanceLaneResolver.Resolve(PlannerContract(), inputs);
            var floored = GovernanceLaneResolver.Resolve(WithMarker(PlannerContract(), "human-gate"), inputs);

            // Assert
            Assert.AreEqual(expected, clean.EffectiveRiskClass);
            Assert.AreEqual(expected == RiskClass.Low ? GovernanceLane.Light : GovernanceLane.Full, clean.Lane);
            Assert.AreEqual(
                RiskFloor.Max(expected, RiskClass.Medium), floored.EffectiveRiskClass, "an input never lowers the Medium floor");
        }

        private ExecutionContract PlannerContract() => new Planner().Plan("make the failing tests pass", _workingDir, Ulid.New());

        private static ExecutionContract WithMarker(ExecutionContract contract, string marker) => marker switch
        {
            "action-surface" => AddAction(contract, new ActionDescriptor((ActionKind)99, EmptySchema, [new PathGlobBound("src/**")])),
            "write-absolute" => ReplaceBounds(contract, ActionKind.EditFile, [new PathGlobBound("C:/elsewhere/**")]),
            "write-rooted" => ReplaceBounds(contract, ActionKind.ReplaceInFile, [new PathGlobBound("src/**,/etc/**")]),
            "write-parent" => ReplaceBounds(contract, ActionKind.EditFile, [new PathGlobBound("src/../../**")]),
            "write-unbounded" => ReplaceBounds(contract, ActionKind.EditFile, []),
            "write-command-bound" => ReplaceBounds(contract, ActionKind.EditFile, [new CommandBound("dotnet test")]),
            "write-labelled-read" => AddAction(contract, new ActionDescriptor(ActionKind.ReadFile, EmptySchema, [new PathGlobBound("~/**")], ToolClass.Write)),
            "run-tests-unbounded" => ReplaceBounds(contract, ActionKind.RunTests, []),
            "run-tests-path-bound" => ReplaceBounds(contract, ActionKind.RunTests, [new PathGlobBound("**")]),
            "idempotency" => contract with { IdempotencyRequiredFor = [ActionKind.EditFile] },
            "human-gate" => contract with { HumanGatePolicy = new HumanGatePolicy([ActionKind.EditFile]) },
            "consequence-irreversible" => contract with { CheckpointPolicy = new CheckpointPolicy("irreversible") },
            "consequence-undeclared" => contract with { CheckpointPolicy = null },
            "prose-only-criterion" => contract with
            {
                SuccessCriteria = [.. contract.SuccessCriteria, new SuccessCriterion("reads-well", "the code reads well", new ExitCodeCheck(string.Empty, 0), ProseOnly: true)],
            },
            "no-criteria" => contract with { SuccessCriteria = [] },
            _ => throw new ArgumentOutOfRangeException(nameof(marker), marker, "unknown marker"),
        };

        private static ExecutionContract AddAction(ExecutionContract contract, ActionDescriptor action)
            => contract with { AllowedActions = [.. contract.AllowedActions, action] };

        private static ExecutionContract ReplaceBounds(ExecutionContract contract, ActionKind kind, IReadOnlyList<BoundSpec> bounds)
            => contract with
            {
                AllowedActions = [.. contract.AllowedActions.Select(a => a.Kind == kind ? a with { Bounded = bounds } : a)],
            };
    }
}
