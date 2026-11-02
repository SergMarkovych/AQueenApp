using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using AQueen.Types.Gateway;

namespace AQueen.App.Engine.Ants.Ide;

// ADR-0025 D1 (AB#875): the agent's structured way to say which new tests prove which criterion.
// A control-plane tool like ask_owner: IdeAnt handles it in the loop (it never reaches the
// dispatcher, changes no file and writes no ledger step), and offers it only on a run the
// feature proof applies to, so every other run's tools and prompts are unchanged. The model's
// call is journaled with its response, so a resume rebuilds the same mapping. The last call wins.
internal static class MapTestsTool
{
    public const string Name = "map_tests";

    public const string Nudge =
        "Every check passes, but you have not yet said, without problems, which new tests prove each criterion. Call map_tests "
        + "with each criterion id and the full names (Namespace.Class.Method) of the new tests that prove it, "
        + "then reply with a short summary and NO tool call.";

    private const string Description =
        "Say which of your NEW tests prove each criterion. Input: { criteria: [ { criterionId, tests: "
        + "[\"Namespace.Class.Method\", ...] } ] }. Name each test method by its full name, without arguments; "
        + "every data row of a mapped method counts. Map every criterion listed "
        + "for this task. Each mapped test must fail an assertion on the code as it was before your change and "
        + "pass after it; tests that were already there do not count. Call it again to replace the mapping.";

    private static readonly JsonElement Schema = JsonDocument.Parse(
        """
        {
          "type": "object",
          "required": ["criteria"],
          "properties": {
            "criteria": {
              "type": "array",
              "items": {
                "type": "object",
                "required": ["criterionId", "tests"],
                "properties": {
                  "criterionId": { "type": "string" },
                  "tests": { "type": "array", "items": { "type": "string" } }
                }
              }
            }
          }
        }
        """).RootElement;

    public static ToolDefinition Definition { get; } = new(Name, Description, Schema, new CacheControl("ephemeral"));

    public static bool Is(string toolName) => string.Equals(toolName, Name, StringComparison.Ordinal);

    // The mapping to record (null when the input has the wrong shape), the tool result to send
    // back, and whether the mapping is clean. Problems the host can see without running anything
    // are named in the result so the agent can fix them; the proof re-checks everything when the
    // run ends. Only a clean mapping may end the run.
    public static (TestMapping Mapping, JsonElement Output, bool IsError, bool Clean) Record(JsonElement input, IReadOnlyList<SuccessCriterion> provable)
    {
        ArgumentNullException.ThrowIfNull(provable);
        var mapping = TestMapping.Parse(input, out var failure);
        if (mapping is null)
        {
            return (null, Output(new JsonObject { ["error"] = failure }), true, false);
        }

        var known = provable.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var problems = new JsonArray();
        foreach (var entry in mapping.Criteria.Where(c => !known.Contains(c.CriterionId)))
        {
            problems.Add($"'{entry.CriterionId}' is not a criterion that needs tests; use one of: {string.Join(", ", known)}");
        }
        foreach (var criterion in provable.Where(c => mapping.TestsOf(c.Id).Count == 0))
        {
            problems.Add($"no test is mapped to '{criterion.Id}'");
        }
        foreach (var test in mapping.Criteria.SelectMany(c => c.Tests).Distinct(StringComparer.Ordinal).Where(t => !TestMapping.IsFullName(t)))
        {
            problems.Add($"'{test}' is not a test's full name (Namespace.Class.Method)");
        }

        var clean = problems.Count == 0;
        return (mapping, Output(new JsonObject { ["recorded"] = true, ["problems"] = problems }), false, clean);
    }

    private static JsonElement Output(JsonObject value) => JsonSerializer.SerializeToElement(value);
}
