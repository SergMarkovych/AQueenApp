using System.Text.Json;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Serialization;
using AQueen.Types.Time;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueenAppTest.Types;

[TestClass]
public class ContractValidatorTests
{
    [TestMethod]
    public void ExistingContract_NoReferenceTests_ZeroViolations()
    {
        var contract = MinimalContract(@"C:\sandbox\working", verificationRules:
        [
            new VerificationRule("post-edit-tests", ActionKind.EditFile, new ExitCodeCheck("dotnet test", 0)),
        ]);

        var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);

        Assert.AreEqual(0, violations.Count, string.Join("; ", violations));
    }

    [TestMethod]
    public void ReferenceTests_SourceOutsideWorkingDir_Passes()
    {
        var contract = MinimalContract(@"C:\sandbox\working", successCriteria:
        [
            new SuccessCriterion("ref-tests-pass", "hidden reference tests pass",
                new ReferenceTestsCheck(@"C:\sandbox\reference\tests", "dotnet test", 0)),
        ]);

        var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);

        Assert.AreEqual(0, violations.Count, string.Join("; ", violations));
    }

    [TestMethod]
    public void ReferenceTests_SourceInsideWorkingDir_FlagsViolation()
    {
        var contract = MinimalContract(@"C:\sandbox\working", successCriteria:
        [
            new SuccessCriterion("ref-tests-pass", "hidden reference tests pass",
                new ReferenceTestsCheck(@"C:\sandbox\working\hidden", "dotnet test", 0)),
        ]);

        var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);

        Assert.AreEqual(1, violations.Count);
        StringAssert.Contains(violations[0], "ref-tests-pass");
        StringAssert.Contains(violations[0], "sandbox-leak");
    }

    [TestMethod]
    public void ReferenceTests_SourceEqualToWorkingDir_FlagsViolation()
    {
        var contract = MinimalContract(@"C:\sandbox\working", verificationRules:
        [
            new VerificationRule("ref-tests", ActionKind.RunTests,
                new ReferenceTestsCheck(@"C:\sandbox\working", "dotnet test", 0)),
        ]);

        var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);

        Assert.AreEqual(1, violations.Count);
    }

    [TestMethod]
    public void ReferenceTests_SourceLooksLikePrefixButIsSibling_Passes()
    {
        // Path containment must not false-positive on string-prefix matches —
        // C:\sandbox\working-other shares string prefix with C:\sandbox\working but is a sibling.
        var contract = MinimalContract(@"C:\sandbox\working", successCriteria:
        [
            new SuccessCriterion("ref-tests-pass", "hidden reference tests pass",
                new ReferenceTestsCheck(@"C:\sandbox\working-other\tests", "dotnet test", 0)),
        ]);

        var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);

        Assert.AreEqual(0, violations.Count, string.Join("; ", violations));
    }

    [TestMethod]
    public void ReferenceTests_EmptySource_FlagsViolation()
    {
        var contract = MinimalContract(@"C:\sandbox\working", successCriteria:
        [
            new SuccessCriterion("ref-tests-pass", "hidden reference tests pass",
                new ReferenceTestsCheck("", "dotnet test", 0)),
        ]);

        var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);

        Assert.AreEqual(1, violations.Count);
        StringAssert.Contains(violations[0], "empty");
    }

    [TestMethod]
    public void AllMachineCheckableCriteriaHoldout_NoProducerVisibleTarget_FlagsViolation()
    {
        // AB#749: the only machine-checkable criterion is holdout, and the sole
        // producer-visible criterion is a domainCheck (not machine-checkable). The
        // producer has nothing falsifiable to target -> violation.
        var contract = MinimalContract(@"C:\sandbox\working", successCriteria:
        [
            new SuccessCriterion("visible-domain", "domain judgement",
                new DomainCheck("d", "r", JsonDocument.Parse("{}").RootElement)),
            new SuccessCriterion("holdout-tests", "hidden tests pass",
                new ExitCodeCheck("dotnet test", 0), Holdout: true),
        ]);

        var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);

        Assert.AreEqual(1, violations.Count, string.Join("; ", violations));
        StringAssert.Contains(violations[0], "PRODUCER-VISIBLE");
    }

    [TestMethod]
    public void VisibleMachineCheckable_PlusHoldout_NoViolation()
    {
        // A visible machine-checkable criterion satisfies the producer-target rule;
        // an additional holdout criterion is allowed alongside it.
        var contract = MinimalContract(@"C:\sandbox\working", successCriteria:
        [
            new SuccessCriterion("visible-tests", "tests pass",
                new ExitCodeCheck("dotnet test", 0)),
            new SuccessCriterion("holdout-guard", "hidden guard",
                new ExitCodeCheck("dotnet test --filter Hidden", 0), Holdout: true),
        ]);

        var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);

        Assert.AreEqual(0, violations.Count, string.Join("; ", violations));
    }

    [TestMethod]
    public void IsPathInside_ExactMatch_True()
    {
        Assert.IsTrue(ContractValidator.IsPathInside(@"C:\sandbox\working", @"C:\sandbox\working"));
    }

    [TestMethod]
    public void IsPathInside_SubdirOfBase_True()
    {
        Assert.IsTrue(ContractValidator.IsPathInside(@"C:\sandbox\working\src\Calculator.cs", @"C:\sandbox\working"));
    }

    [TestMethod]
    public void IsPathInside_Sibling_False()
    {
        Assert.IsFalse(ContractValidator.IsPathInside(@"C:\sandbox\other", @"C:\sandbox\working"));
    }

    [TestMethod]
    public void IsPathInside_SharedPrefixSibling_False()
    {
        // The classic StartsWith trap.
        Assert.IsFalse(ContractValidator.IsPathInside(@"C:\sandbox\working-other", @"C:\sandbox\working"));
    }

    [TestMethod]
    public void IsPathInside_Parent_False()
    {
        Assert.IsFalse(ContractValidator.IsPathInside(@"C:\sandbox", @"C:\sandbox\working"));
    }

    [TestMethod]
    public void Serialize_ReferenceTestsCheck_RoundTripsViaPolymorphicDiscriminator()
    {
        var check = new ReferenceTestsCheck(@"C:\sandbox\reference\tests", "dotnet test", 0);

        var json = JsonSerializer.Serialize<CheckSpec>(check, AQueenJson.Options);

        StringAssert.Contains(json, "\"kind\":\"referenceTests\"");
        StringAssert.Contains(json, "C:");

        var deserialized = JsonSerializer.Deserialize<CheckSpec>(json, AQueenJson.Options);

        Assert.IsInstanceOfType<ReferenceTestsCheck>(deserialized);
        var rt = (ReferenceTestsCheck)deserialized!;
        Assert.AreEqual(@"C:\sandbox\reference\tests", rt.Source);
        Assert.AreEqual("dotnet test", rt.Command);
        Assert.AreEqual(0, rt.Expected);
    }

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
