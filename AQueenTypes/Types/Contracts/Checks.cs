using System.Text.Json;
using System.Text.Json.Serialization;

namespace AQueen.Types.Contracts;

// Discriminated union: { "kind": "exitCode" | "fileUnchanged" | "referenceTests", ... }.
// New CheckSpec kinds are added when a real demo needs them — see
// docs/03-execution-truth.md §3.2 and docs/adr/0010-ambiguous-goal-fixtures.md.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(ExitCodeCheck), typeDiscriminator: "exitCode")]
[JsonDerivedType(typeof(FileUnchangedCheck), typeDiscriminator: "fileUnchanged")]
[JsonDerivedType(typeof(ExistingFilesUnchangedCheck), typeDiscriminator: "existingFilesUnchanged")]
[JsonDerivedType(typeof(ProductionChangedCheck), typeDiscriminator: "productionChanged")]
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

// ADR-0025 AD-1: harness-only, never drafted by a model. Glob is the test roots (an OR-list of
// "<dir>/**"). Passes while every file under Glob at run start keeps its path, letter case and
// content, no new file there takes the name of one in another letter case, and no build
// configuration file anywhere in the tree is added, changed or removed. A new file under Glob is
// allowed. Compared by content hash against the run-start snapshot.
public sealed record ExistingFilesUnchangedCheck(string Glob) : CheckSpec;

// ADR-0025 D2 (AB#913): harness-only, never drafted by a model; the "Clean up code" proof that the
// run changed something. TestGlob is the run's frozen test files (an OR-list of "<dir>/**").
// Passes when at least one file outside TestGlob that is not build configuration was created,
// changed or deleted, compared by content hash against the run-start manifest of every file.
public sealed record ProductionChangedCheck(string TestGlob) : CheckSpec;

// ADR-0010: Source is a path OUTSIDE the contract's EnvironmentSpec.WorkingDir,
// holding a hidden test set. At run end, the ReferenceTestsRunner (phase 2)
// copies Source/tests/* into WorkingDir/tests/ and invokes Command; the
// criterion passes when the exit code matches Expected. The
// source-must-be-outside-workingDir invariant is enforced by
// ContractValidator at contract load time (phase 1).
public sealed record ReferenceTestsCheck(string Source, string Command, int Expected) : CheckSpec;

public sealed record DomainCheck(string DomainId, string RuleId, JsonElement Params) : CheckSpec;
