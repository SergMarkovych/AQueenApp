using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Serialization;
using AQueen.Types.Time;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueenAppTest.Types.Contracts;

// AB#559: the spec-required declarative contract fields must round-trip through
// AQueenJson and the validator must enforce them.
[TestClass]
public class ExecutionContractFieldsTests
{
    [TestMethod]
    public void NewFields_RoundTripThroughAQueenJson()
    {
        var contract = ContractWithNewFields();

        var json = JsonSerializer.Serialize(contract, AQueenJson.Options);
        var roundTripped = JsonSerializer.Deserialize<ExecutionContract>(json, AQueenJson.Options);

        Assert.IsNotNull(roundTripped);
        Assert.AreEqual(RiskClass.High, roundTripped.RiskClass);
        Assert.IsTrue(roundTripped.EvidenceRequired);
        Assert.AreEqual("2.5", roundTripped.SchemaVersion);
        Assert.AreEqual(7, roundTripped.RepetitionsK);

        Assert.IsNotNull(roundTripped.CheckpointPolicy);
        Assert.AreEqual("irreversible", roundTripped.CheckpointPolicy.ConsequenceOfLoss);

        Assert.IsNotNull(roundTripped.HumanGatePolicy);
        CollectionAssert.AreEqual(
            new[] { ActionKind.EditFile, ActionKind.RunTests },
            roundTripped.HumanGatePolicy.RequireApprovalFor.ToList());

        Assert.IsNotNull(roundTripped.IdempotencyRequiredFor);
        CollectionAssert.AreEqual(
            new[] { ActionKind.EditFile },
            roundTripped.IdempotencyRequiredFor.ToList());

        Assert.IsNotNull(roundTripped.ProgressGuard);
        Assert.AreEqual(5, roundTripped.ProgressGuard.NoProgressLimit);

        Assert.AreEqual(ToolClass.Read, roundTripped.AllowedActions[0].ToolClass);
    }

    [TestMethod]
    public void Validate_RepetitionsKBelowFour_FlagsViolation()
    {
        var contract = MinimalContract() with { RepetitionsK = 2 };

        var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);

        Assert.AreEqual(1, violations.Count, string.Join("; ", violations));
        StringAssert.Contains(violations[0], ">= 4");
    }

    [TestMethod]
    public void Validate_RepetitionsKAtFour_NoViolation()
    {
        var contract = MinimalContract() with { RepetitionsK = 4 };

        var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);

        Assert.AreEqual(0, violations.Count, string.Join("; ", violations));
    }

    [TestMethod]
    public void Validate_ProgressGuardZero_FlagsViolation()
    {
        var contract = MinimalContract() with { ProgressGuard = new ProgressGuard(0) };

        var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);

        Assert.AreEqual(1, violations.Count, string.Join("; ", violations));
        StringAssert.Contains(violations[0], "noProgressLimit");
    }

    [TestMethod]
    public void Validate_RiskClassBlocked_FlagsViolation()
    {
        var contract = MinimalContract() with { RiskClass = RiskClass.Blocked };

        var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);

        Assert.AreEqual(1, violations.Count, string.Join("; ", violations));
        StringAssert.Contains(violations[0], "riskClass is 'blocked'");
        StringAssert.Contains(violations[0], "execution blocked");
    }

    [TestMethod]
    [DataRow(RiskClass.Low)]
    [DataRow(RiskClass.Medium)]
    [DataRow(RiskClass.High)]
    public void Validate_NonBlockedRiskClass_NoViolation(RiskClass riskClass)
    {
        var contract = MinimalContract() with { RiskClass = riskClass };

        var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);

        Assert.AreEqual(0, violations.Count, string.Join("; ", violations));
    }

    [TestMethod]
    public void OldContractJson_MissingNewFields_HydratesToSafeDefaults_AndValidates()
    {
        var json = JsonSerializer.Serialize(MinimalContract(), AQueenJson.Options);
        var node = JsonNode.Parse(json)!.AsObject();
        foreach (var key in new[]
        {
            "riskClass", "evidenceRequired", "schemaVersion", "repetitionsK",
            "checkpointPolicy", "humanGatePolicy", "idempotencyRequiredFor", "progressGuard",
        })
        {
            node.Remove(key);
        }

        var hydrated = JsonSerializer.Deserialize<ExecutionContract>(node.ToJsonString(), AQueenJson.Options);

        Assert.IsNotNull(hydrated);
        Assert.AreEqual(RiskClass.Low, hydrated.RiskClass);
        Assert.AreEqual(4, hydrated.RepetitionsK);
        Assert.AreEqual("1.0", hydrated.SchemaVersion);
        Assert.IsNull(hydrated.CheckpointPolicy);
        Assert.IsNull(hydrated.ProgressGuard);
        Assert.AreEqual(0, ContractValidator.Validate(hydrated, ActionCapabilityTable.Default).Count);
    }

    private static JsonElement EmptySchema() => JsonDocument.Parse("{}").RootElement;

    private static ExecutionContract ContractWithNewFields()
    {
        return MinimalContract() with
        {
            AllowedActions =
            [
                new ActionDescriptor(ActionKind.ReadFile, EmptySchema(), [new PathGlobBound("**")], ToolClass.Read),
            ],
            RiskClass = RiskClass.High,
            EvidenceRequired = true,
            SchemaVersion = "2.5",
            RepetitionsK = 7,
            CheckpointPolicy = new CheckpointPolicy("irreversible"),
            HumanGatePolicy = new HumanGatePolicy([ActionKind.EditFile, ActionKind.RunTests]),
            IdempotencyRequiredFor = [ActionKind.EditFile],
            ProgressGuard = new ProgressGuard(5),
        };
    }

    private static ExecutionContract MinimalContract()
    {
        var now = DateTimeOffset.UtcNow;
        return new ExecutionContract(
            ContractId: Ulid.New(),
            RunId: Ulid.New(),
            TaskId: Ulid.New(),
            ParentContractId: null,
            Goal: "test goal",
            Environment: new EnvironmentSpec(EnvironmentKind.Ide, @"C:\sandbox\working", "dotnet test"),
            SuccessCriteria: [],
            FailureConditions: [],
            VerificationRules: [],
            AllowedActions: [],
            ForbiddenActions: [],
            ObservationSchema: EmptySchema(),
            MaxSteps: 12,
            Timeout: Duration.Parse("PT5M"),
            TokenBudget: 200000,
            CostBudget: new Money("USD", "1.00"),
            AutonomyLevel: AutonomyLevel.Bounded,
            RuntimePolicyRef: "v1-default",
            TracePolicyRef: "v1-default",
            ModelProfileRef: "claude-sonnet-4-6",
            CreatedAt: now,
            SealedAt: now,
            ExpiresAt: now.AddMinutes(5));
    }
}
