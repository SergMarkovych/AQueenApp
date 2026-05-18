using System.Text;
using System.Text.Json;
using AQueen.App.Engine.ModelGateway;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;

namespace AQueen.App.Engine.Repair;

// ADR-0009 phase 2. Observational quality grader that runs AFTER the
// mechanical Critic. Takes the working-dir diff and the goal; emits a
// SemanticGrade ∈ {Pass, Concerns} that flags suspect mechanical passes
// without ever blocking them. Cannot promote to Fail (Fail is reserved
// for mechanical criteria; the grader is purely observational).
//
// Prompt design follows the LLM-as-judge best practices captured in the
// 2026 web-search synthesis: RCAF structure (role / rubric / action /
// format), chain-of-thought reasoning gated by the strict tool-call
// schema, anchor examples for Pass vs Concerns, anti-hallucination
// constraint ("do not invent paths not in the diff"). The Critic's own
// confabulation history (Critic.cs:131-135) is the design's load-bearing
// caution — keep the grader's scope narrow and the verdict surface tight.
public sealed class SemanticGrader
{
    private const string CallerActorId = "semantic-grader";
    private const string SubmitGradeTool = "submit_grade";

    private const string SystemRole =
        "You are the SemanticGrader for AQueen. The mechanical floor for this run already passed "
        + "(tests exited 0 and the test files were not modified). Your job is observational: "
        + "inspect the agent's working-dir DIFF against the GOAL and either confirm the changes "
        + "plausibly implement the goal (grade: pass) or raise specific concerns about "
        + "completeness / correctness (grade: concerns) that the mechanical test exit code did NOT catch.\n\n"
        + "What to LOOK FOR (Concerns):\n"
        + "- Alias methods left behind during a rename (new method delegating to the old; old not removed).\n"
        + "- Partial refactors where SOME call sites were updated but others still reference the old shape.\n"
        + "- Orphan additions: new methods / classes that nothing calls.\n"
        + "- Dead code left after a fix (commented-out old impl, unreachable branches).\n"
        + "- Changes that satisfy the failing test in a way unrelated to the goal (e.g. hardcoding the expected value).\n\n"
        + "What to IGNORE (NOT your job):\n"
        + "- Trajectory issues (wandering, ignored bounds) — the Critic handles those.\n"
        + "- Style preferences, naming conventions, micro-optimizations.\n"
        + "- Whether the tests are well-written (tests/ is immutable).\n\n"
        + "Hard rules:\n"
        + "- Do NOT invent file paths, function names, or symbols not present in the provided DIFF. "
        + "If you cannot point at a specific file/line in the diff for a concern, the concern is not legitimate.\n"
        + "- A mechanical Pass cannot become Fail through this grader. Your verdict is either pass or concerns.\n"
        + "- Concerns must cite at least one specific file path from the DIFF.\n\n"
        + "Submit via the submit_grade tool. Do not answer in free text.\n\n"
        + "Anchor examples:\n"
        + "  PASS — Goal: 'fix Add to return x+y'. Diff: src/Calculator.cs Add() body changed from `x - y` to `x + y`. "
        + "Clean, scoped, matches goal. grade=pass.\n"
        + "  CONCERNS — Goal: 'rename ComputeTotal to Total'. Diff: src/Order.cs adds new `Total()` returning `ComputeTotal()`; "
        + "src/Receipt.cs unchanged still calls ComputeTotal. grade=concerns, notes cite src/Receipt.cs:N still using old name.";

    private static readonly JsonElement GradeToolSchema = JsonDocument.Parse(
        """
        {
          "type": "object",
          "required": ["grade", "notes"],
          "properties": {
            "grade": { "type": "string", "enum": ["pass", "concerns"] },
            "notes": { "type": "string" }
          }
        }
        """).RootElement;

    private readonly IModelGateway _gateway;

    public SemanticGrader(IModelGateway gateway)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        _gateway = gateway;
    }

    public async Task<(SemanticGrade Grade, string Notes)?> GradeAsync(
        ExecutionContract contract,
        DiffSnapshot diff,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(diff);

        // Skip the LLM call when there's nothing to grade — agent made no
        // visible edits. Returning null signals "no grade available," which
        // Queen surfaces as Outcome.SemanticGrade == null (omitted in JSON).
        if (diff.Entries.Count == 0)
        {
            return null;
        }

        var tools = new[]
        {
            new ToolDefinition(
                Name: SubmitGradeTool,
                Description: "Submit the semantic grade. grade is one of pass / concerns. Concerns MUST cite at least one specific file path from the diff. Notes are a one or two sentence rationale.",
                InputSchema: GradeToolSchema,
                CacheControl: null),
        };

        var request = new ModelRequest(
            RunId: contract.RunId,
            ContractId: contract.ContractId,
            TaskId: contract.TaskId,
            StepNumber: 0,
            CallerActorId: CallerActorId,
            ModelProfileRef: contract.ModelProfileRef,
            SystemPrompt: [new SystemPromptPart(SystemRole, null)],
            Messages: [new Message(MessageRole.User, [new TextBlock(BuildGradePrompt(contract, diff))])],
            Tools: tools,
            MaxOutputTokens: 4096,
            Temperature: 0m,
            StopSequences: [],
            CacheStrategy: CacheStrategy.None,
            ToolChoice: ToolChoice.Required);

        var response = await _gateway.CallAsync(request, ct).ConfigureAwait(false);

        var toolUse = response.Content
            .OfType<ToolUseBlock>()
            .FirstOrDefault(t => string.Equals(t.Name, SubmitGradeTool, StringComparison.Ordinal));
        var parsed = toolUse is not null
            ? ParseToolInput(toolUse.Input)
            : ParseTextFallback(string.Join("\n", response.Content.OfType<TextBlock>().Select(t => t.Text)));
        return EnforcePathCitation(parsed, diff);
    }

    // ADR-0009 anti-confabulation guard: when the model EXPLICITLY returned
    // grade=concerns, the notes MUST cite at least one path from the diff.
    // If not, demote to Pass with an explanatory note. Defensive against the
    // same failure mode that bit the Critic (Critic.cs:131-135) — soft-prompt
    // rule honored by the parser, not just stated in the system prompt.
    //
    // Fallback Concerns (parse error, unknown grade string) are NOT subject
    // to this rule — they're "system can't tell" signals, not deliberate
    // model judgments, and demoting them would suppress diagnostic info.
    internal static (SemanticGrade Grade, string Notes) EnforcePathCitation(
        (SemanticGrade Grade, string Notes, bool GradeWasExplicit) parsed,
        DiffSnapshot diff)
    {
        if (parsed.Grade != SemanticGrade.Concerns || !parsed.GradeWasExplicit)
        {
            return (parsed.Grade, parsed.Notes);
        }
        var citedAny = diff.Entries.Any(e =>
            !string.IsNullOrEmpty(e.Path)
            && parsed.Notes.Contains(e.Path, StringComparison.Ordinal));
        if (citedAny)
        {
            return (parsed.Grade, parsed.Notes);
        }
        return (SemanticGrade.Pass,
            $"Concerns demoted to Pass (grader returned concerns without citing any path from the diff). Original notes: {parsed.Notes}");
    }

    internal static string BuildGradePrompt(ExecutionContract contract, DiffSnapshot diff)
    {
        var sb = new StringBuilder();
        sb.Append("GOAL: ").Append(contract.Goal).Append("\n\n");
        sb.Append("DIFF (").Append(diff.Entries.Count).Append(" file(s)");
        if (diff.Truncated) { sb.Append(", truncated"); }
        sb.Append("):\n\n");

        foreach (var entry in diff.Entries)
        {
            sb.Append("--- ").Append(entry.Path)
              .Append("  [").Append(entry.Status.ToString().ToLowerInvariant()).Append(']')
              .Append(" ---\n");
            sb.Append("BEFORE:\n").Append(entry.BeforeContent).Append("\n\n");
            sb.Append("AFTER:\n").Append(entry.AfterContent).Append("\n\n");
        }

        sb.Append("Think step by step about whether the AFTER content plausibly implements the GOAL. ");
        sb.Append("Then call submit_grade with your verdict. ");
        sb.Append("Concerns must cite at least one path from the diff above.");
        return sb.ToString();
    }

    // Returns (grade, notes, gradeWasExplicit). gradeWasExplicit=true means
    // the model literally returned grade="concerns" (vs falling back to
    // Concerns because of an unknown grade string or missing field) —
    // EnforcePathCitation uses this to decide whether to apply the citation
    // rule. Fallback Concerns are kept as "system can't tell" signals.
    private static (SemanticGrade Grade, string Notes, bool GradeWasExplicit) ParseToolInput(JsonElement input)
    {
        var gradeStr = input.TryGetProperty("grade", out var g) ? g.GetString() : null;
        var grade = MapGrade(gradeStr);
        var explicitConcerns = string.Equals(gradeStr, "concerns", StringComparison.Ordinal);
        var notes = input.TryGetProperty("notes", out var n)
            ? n.GetString() ?? string.Empty
            : string.Empty;
        return (grade, notes, explicitConcerns);
    }

    private static (SemanticGrade Grade, string Notes, bool GradeWasExplicit) ParseTextFallback(string responseText)
    {
        var open = responseText.IndexOf('{', StringComparison.Ordinal);
        var close = responseText.LastIndexOf('}');
        if (open >= 0 && close > open)
        {
            try
            {
                using var doc = JsonDocument.Parse(responseText[open..(close + 1)]);
                var gradeStr = doc.RootElement.TryGetProperty("grade", out var g) ? g.GetString() : null;
                var grade = MapGrade(gradeStr);
                // AB#36: text-fallback path with embedded JSON is NOT explicit.
                // The canonical path for an explicit grade is the submit_grade
                // tool call; if the model declined to use it, treat its
                // embedded JSON as a "system can't tell" signal — same as
                // the unparseable case. Prevents path-citation rule from
                // demoting Concerns that arrived via the non-canonical path.
                var explicitConcerns = false;
                var notes = doc.RootElement.TryGetProperty("notes", out var n)
                    ? n.GetString() ?? string.Empty
                    : string.Empty;
                return (grade, notes, explicitConcerns);
            }
            catch (JsonException)
            {
                // Fall through to the unparseable-response path.
            }
        }

        // Unparseable response — preserve Concerns as a diagnostic signal;
        // path-citation rule does NOT apply (gradeWasExplicit=false).
        return (SemanticGrade.Concerns,
            "SemanticGrader returned no submit_grade tool call and the response was not parseable JSON: " + responseText,
            false);
    }

    private static SemanticGrade MapGrade(string? gradeText) => gradeText switch
    {
        "pass" => SemanticGrade.Pass,
        "concerns" => SemanticGrade.Concerns,
        _ => SemanticGrade.Concerns,
    };
}
