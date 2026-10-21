using System.Text.Json;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Time;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueenAppTest.Types.Contracts;

// validate_before_execute semantic rule (AB#530): mirrors
// tools/contract/validate_contract.py:47-54 — a contract with success criteria
// but no machine-checkable one is a spec-smell and is blocked.
[TestClass]
public class ContractValidatorSemanticTests
{
    [TestMethod]
    public void SuccessCriteria_OnlyDomainCheck_FlagsMachineCheckableViolation()
    {
        var contract = MinimalContract(@"C:\sandbox\working", successCriteria:
        [
            new SuccessCriterion("domain-only", "a non-machine-checkable domain rule",
                new DomainCheck("some-domain", "rule-1", EmptyParams())),
        ]);

        var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);

        Assert.AreEqual(1, violations.Count, string.Join("; ", violations));
        StringAssert.Contains(violations[0], "machine-checkable");
        StringAssert.Contains(violations[0], "execution blocked");
    }

    [TestMethod]
    public void SuccessCriteria_IncludesExitCodeCheck_NoMachineCheckableViolation()
    {
        var contract = MinimalContract(@"C:\sandbox\working", successCriteria:
        [
            new SuccessCriterion("domain-only", "a non-machine-checkable domain rule",
                new DomainCheck("some-domain", "rule-1", EmptyParams())),
            new SuccessCriterion("tests-pass", "dotnet test exits 0",
                new ExitCodeCheck("dotnet test", 0)),
        ]);

        var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);

        Assert.AreEqual(0, violations.Count, string.Join("; ", violations));
    }

    [TestMethod]
    public void SuccessCriteria_IncludesFileUnchangedCheck_NoMachineCheckableViolation()
    {
        var contract = MinimalContract(@"C:\sandbox\working", successCriteria:
        [
            new SuccessCriterion("domain-only", "a non-machine-checkable domain rule",
                new DomainCheck("some-domain", "rule-1", EmptyParams())),
            new SuccessCriterion("tests-untouched", "no file under tests/ is modified",
                new FileUnchangedCheck("tests/**")),
        ]);

        var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);

        Assert.AreEqual(0, violations.Count, string.Join("; ", violations));
    }

    [TestMethod]
    public void SuccessCriteria_IncludesReferenceTestsCheck_NoMachineCheckableViolation()
    {
        // Source must be OUTSIDE workingDir to avoid the sandbox-leak rule, so
        // this test isolates the machine-checkable rule.
        var contract = MinimalContract(@"C:\sandbox\working", successCriteria:
        [
            new SuccessCriterion("domain-only", "a non-machine-checkable domain rule",
                new DomainCheck("some-domain", "rule-1", EmptyParams())),
            new SuccessCriterion("ref-tests-pass", "hidden reference tests pass",
                new ReferenceTestsCheck(@"C:\sandbox\reference\tests", "dotnet test", 0)),
        ]);

        var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);

        Assert.AreEqual(0, violations.Count, string.Join("; ", violations));
    }

    [TestMethod]
    public void SuccessCriteria_Empty_NoMachineCheckableViolation()
    {
        // Matches validate_contract.py:50 `if crits and not machine` — empty
        // criteria does not trigger the rule.
        var contract = MinimalContract(@"C:\sandbox\working", successCriteria: []);

        var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);

        Assert.AreEqual(0, violations.Count, string.Join("; ", violations));
    }

    [TestMethod]
    public void ContractValidationException_CarriesViolationsInMessageAndProperty()
    {
        var violations = new[] { "rule-a failed", "rule-b failed" };

        var ex = new ContractValidationException(violations);

        CollectionAssert.AreEqual(violations, ex.Violations.ToList());
        StringAssert.Contains(ex.Message, "rule-a failed");
        StringAssert.Contains(ex.Message, "rule-b failed");
    }

    private static JsonElement EmptyParams() => JsonDocument.Parse("{}").RootElement;

    private static ExecutionContract MinimalContract(
        string workingDir,
        IReadOnlyList<SuccessCriterion>? successCriteria = null,
        IReadOnlyList<VerificationRule>? verificationRules = null)
    {
        var empty = JsonDocument.Parse("{}").RootElement;
        var now = DateTimeOffset.UtcNow;
        return new ExecutionContract(
            ContractId: Ulid.New(),
            RunId: Ulid.New(),
            TaskId: Ulid.New(),
            ParentContractId: null,
            Goal: "test goal",
            Environment: new EnvironmentSpec(EnvironmentKind.Ide, workingDir, "dotnet test"),
            SuccessCriteria: successCriteria ?? [],
            FailureConditions: [],
            VerificationRules: verificationRules ?? [],
            AllowedActions: [],
            ForbiddenActions: [],
            ObservationSchema: empty,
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
