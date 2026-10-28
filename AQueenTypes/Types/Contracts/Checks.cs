using System.Text.Json;
using System.Text.Json.Serialization;

namespace AQueen.Types.Contracts;

// Discriminated union: { "kind": "exitCode" | "fileUnchanged" | "referenceTests", ... }.
// New CheckSpec kinds are added when a real demo needs them — see
// docs/03-execution-truth.md §3.2 and docs/adr/0010-ambiguous-goal-fixtures.md.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(ExitCodeCheck), typeDiscriminator: "exitCode")]
[JsonDerivedType(typeof(FileUnchangedCheck), typeDiscriminator: "fileUnchanged")]
[JsonDerivedType(typeof(ReferenceTestsCheck), typeDiscriminator: "referenceTests")]
[JsonDerivedType(typeof(DomainCheck), typeDiscriminator: "domainCheck")]
public abstract record CheckSpec;

public sealed record ExitCodeCheck(string Command, int Expected) : CheckSpec
{
    // AB#861: the check also needs the tests the command listed at run start: graded on the
    // TRX of its own run, at least one test ran and every run-start test ran and passed, and
    // no project file was edited to leave tests out of the build. Omitted from JSON when
    // false, so contracts without it serialize as before.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequireBaselineTests { get; init; }
}

public sealed record FileUnchangedCheck(string Glob) : CheckSpec;

// ADR-0010: Source is a path OUTSIDE the contract's EnvironmentSpec.WorkingDir,
// holding a hidden test set. At run end, the ReferenceTestsRunner (phase 2)
// copies Source/tests/* into WorkingDir/tests/ and invokes Command; the
// criterion passes when the exit code matches Expected. The
// source-must-be-outside-workingDir invariant is enforced by
// ContractValidator at contract load time (phase 1).
public sealed record ReferenceTestsCheck(string Source, string Command, int Expected) : CheckSpec;

public sealed record DomainCheck(string DomainId, string RuleId, JsonElement Params) : CheckSpec;
