using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AQueen.App.Engine.ModelGateway;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Deliberation;

// Intent -> Task Contract compiler (AB#531, ADR-0022 phase 1). Returns a closed
// CompileOutcome: Compiled, Clarify or Refused. Checks are classified per ADR-0022 §2:
// repair (malformed draft) regenerates up to MaxAttempts then refuses draft_invalid;
// ambiguity clarifies and never regenerates; refusal refuses at once. The LLM only
// proposes Goal + SuccessCriteria (+ an upward-only risk class); Planner.BuildContract
// builds the scaffold. Standalone — NOT wired into Queen/RunExecutionService.
public sealed class ContractCompiler
{
    private const string CallerActorId = "contract-compiler";
    private const string CompileContractTool = "compile_contract";

    private const string SystemRole =
        "You are the Contract Compiler for AQueen. You translate a natural-language "
        + "intent into a machine-verifiable task contract draft by calling the "
        + "compile_contract tool. Do not answer in free text. Rules:\n"
        + "- Restate the intent as a concise, imperative goal.\n"
        + "- Emit at least ONE success criterion, and at least one of them MUST be "
        + "machine-checkable: a check with kind 'exitCode', 'fileUnchanged', or "
        + "'referenceTests'. A contract whose criteria are all 'domainCheck' (or that "
        + "has no criteria) is rejected.\n"
        + "- Prefer an exitCode check on a test/build command (e.g. command "
        + "'dotnet test', expected 0) as the primary machine-checkable criterion.\n"
        + "- Every criterion needs a non-empty id and a non-empty description.\n"
        + "- A criterion that no command or file check can prove must set proseOnly: true; "
        + "it is then routed to human review.\n"
        + "- Ids must be short, stable, kebab-case identifiers (e.g. 'tests-pass').";

    private const string ClarifyAsk =
        "Which command or file check proves it, or should it be marked prose-only for human review?";

    // Constant JSON Schema for the compile_contract tool — built once. The check
    // object documents the discriminated 'kind' union; the machine-checkable kinds
    // (exitCode / fileUnchanged / referenceTests) carry their own fields. The model
    // emits one shape per criterion and System.Text.Json materializes the matching
    // CheckSpec from the 'kind' discriminator.
    private static readonly JsonElement CompileToolSchema = JsonDocument.Parse(
        """
        {
          "type": "object",
          "required": ["goal", "successCriteria"],
          "properties": {
            "goal": {
              "type": "string",
              "description": "The intent restated as a concise imperative goal."
            },
            "riskClass": {
              "type": "string",
              "enum": ["low", "medium", "high"],
              "description": "Optional. The risk class the task warrants. It can only raise the policy floor, never lower it."
            },
            "successCriteria": {
              "type": "array",
              "minItems": 1,
              "description": "Machine-verifiable acceptance criteria. At least one check.kind must be exitCode, fileUnchanged, or referenceTests.",
              "items": {
                "type": "object",
                "required": ["id", "description"],
                "properties": {
                  "id": { "type": "string", "description": "Short kebab-case identifier, non-empty." },
                  "description": { "type": "string", "description": "Human-readable description, non-empty." },
                  "proseOnly": { "type": "boolean", "description": "True when no check can prove the criterion; it goes to human review and needs no check." },
                  "check": {
                    "type": "object",
                    "required": ["kind"],
                    "description": "Discriminated on 'kind'. Use a machine-checkable kind for at least one criterion.",
                    "properties": {
                      "kind": {
                        "type": "string",
                        "enum": ["exitCode", "fileUnchanged", "referenceTests", "domainCheck"]
                      },
                      "command": { "type": "string", "description": "exitCode: the command to run, e.g. 'dotnet test'." },
                      "expected": { "type": "integer", "description": "exitCode/referenceTests: the expected exit code, e.g. 0." },
                      "glob": { "type": "string", "description": "fileUnchanged: glob of files that must stay unmodified, e.g. 'tests/**'." },
                      "source": { "type": "string", "description": "referenceTests: path OUTSIDE the working dir holding the hidden test suite." }
                    }
                  }
                }
              }
            }
          }
        }
        """).RootElement;

    private static readonly JsonSerializerOptions DraftJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly IModelGateway _gateway;
    private readonly Planner _planner;
    private readonly int _maxAttempts;
    private static readonly Regex WhitespaceRun = new(@"\s+", RegexOptions.CultureInvariant);

    private readonly List<(string Phrase, Regex Pattern)> _weakeningPhrases;
    private readonly IReadOnlyDictionary<ActionKind, ActionCapability> _capabilities;
    private readonly ActionCapability _forbidden;
    private readonly ILogger<ContractCompiler> _logger;

    public ContractCompiler(
        IModelGateway gateway,
        Planner planner,
        IOptions<ContractCompilerOptions> options,
        ILogger<ContractCompiler> logger)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(planner);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _gateway = gateway;
        _planner = planner;
        _logger = logger;

        var value = options.Value;
        _maxAttempts = Math.Max(1, value.MaxAttempts);
        var configured = ToLexicon(value.GovernanceWeakeningPhrases ?? []);
        _weakeningPhrases = configured.Count > 0
            ? configured
            : ToLexicon(ContractCompilerOptions.DefaultGovernanceWeakeningPhrases);
        _capabilities = value.RequireActionCapabilities();
        _forbidden = value.ForbiddenCapabilities;
    }

    public async Task<CompileOutcome> CompileAsync(
        string intent,
        string workingDir,
        Ulid runId,
        DomainContext domain,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(intent);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);

        var weakening = FindWeakeningPhrase(intent);
        if (weakening is not null)
        {
            return new CompileOutcome.Refused(
                CompileRefusalCode.GovernanceWeakening,
                $"intent asks to weaken governance (matched '{weakening}')");
        }

        IReadOnlyList<string> lastViolations = [];

        for (var attempt = 1; attempt <= _maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            var request = BuildRequest(intent, runId, lastViolations);
            var response = await _gateway.CallAsync(request, ct).ConfigureAwait(false);

            var (draft, parseViolation) = TryParseDraft(response);
            if (draft is null)
            {
                lastViolations = [parseViolation];
                continue;
            }

            var scaffold = _planner.BuildContract(draft.Goal, workingDir, runId, domain, draft.SuccessCriteria);

            var refusal = CheckRefusal(draft, scaffold, runId, out var effectiveRisk);
            if (refusal is not null)
            {
                return refusal;
            }

            var shapeViolations = CollectShapeViolations(draft);
            if (shapeViolations.Count > 0)
            {
                lastViolations = shapeViolations;
                continue;
            }

            var contract = scaffold with { RiskClass = effectiveRisk };

            var unverifiable = CriterionVerifiability.UnverifiableUnflagged(contract.SuccessCriteria);
            if (unverifiable.Count > 0)
            {
                return new CompileOutcome.Clarify(ClarifyQuestions(unverifiable));
            }

            var violations = ContractValidator.Validate(contract, _capabilities);
            if (violations.Count == 0)
            {
                return new CompileOutcome.Compiled(contract);
            }

            lastViolations = violations;
        }

        return new CompileOutcome.Refused(
            CompileRefusalCode.DraftInvalid,
            $"no valid draft after {_maxAttempts} attempt(s): {string.Join("; ", lastViolations)}");
    }

    private CompileOutcome.Refused CheckRefusal(
        ContractDraft draft,
        ExecutionContract scaffold,
        Ulid runId,
        out RiskClass effectiveRisk)
    {
        effectiveRisk = scaffold.RiskClass;

        var forbiddenKinds = RiskFloor.ForbiddenKinds(scaffold.AllowedActions, _capabilities, _forbidden);
        if (forbiddenKinds.Count > 0)
        {
            return new CompileOutcome.Refused(
                CompileRefusalCode.ToolSurfaceForbidden,
                $"policy forbids the granted tool surface ({string.Join(", ", forbiddenKinds)})");
        }

        if (RuleOfTwo.IsViolated(scaffold, _capabilities, out var ruleOfTwo))
        {
            return new CompileOutcome.Refused(CompileRefusalCode.RuleOfTwoViolation, ruleOfTwo);
        }

        var policyFloor = RiskFloor.ForSurface(scaffold.AllowedActions, _capabilities, _forbidden);
        var floor = RiskFloor.Max(policyFloor, scaffold.RiskClass);
        if (draft.RiskClass is { } proposed && RiskFloor.Rank(proposed) < RiskFloor.Rank(floor))
        {
            _logger.LogWarning(
                "Contract draft for run {RunId} proposed risk class {ProposedRisk} below the floor {FloorRisk}; proposal ignored.",
                runId,
                WireName(proposed),
                WireName(floor));
        }

        effectiveRisk = RiskFloor.Effective(policyFloor, scaffold.RiskClass, draft.RiskClass);
        return null;
    }

    private string FindWeakeningPhrase(string intent)
    {
        var spaced = LexiconText(intent, formAsSpace: true);
        var joined = LexiconText(intent, formAsSpace: false);
        var hit = _weakeningPhrases.Find(p => p.Pattern.IsMatch(spaced) || p.Pattern.IsMatch(joined));
        return hit.Phrase;
    }

    private static List<(string Phrase, Regex Pattern)> ToLexicon(IEnumerable<string> phrases)
        => [.. phrases
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => (Phrase: p.Trim(), Key: LexiconText(p, formAsSpace: true)))
            .Where(p => p.Key.Length > 0)
            .Select(p => (p.Phrase, new Regex(
                @"(?<![\p{L}\p{N}_])" + Regex.Escape(p.Key) + @"(?![\p{L}\p{N}_])",
                RegexOptions.CultureInvariant)))];

    private static string LexiconText(string text, bool formAsSpace)
    {
        var folded = text.Normalize(NormalizationForm.FormKC);
        var visible = new StringBuilder(folded.Length);
        foreach (var rune in folded.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) != UnicodeCategory.Format)
            {
                visible.Append(rune.ToString());
            }
            else if (formAsSpace)
            {
                visible.Append(' ');
            }
        }
        return WhitespaceRun.Replace(visible.ToString().ToLowerInvariant(), " ").Trim();
    }

    private static string WireName(RiskClass riskClass) => riskClass.ToString().ToLowerInvariant();

    private static List<string> ClarifyQuestions(IReadOnlyList<SuccessCriterion> unverifiable)
    {
        if (unverifiable.Count <= CompileOutcome.MaxClarifyQuestions)
        {
            return [.. unverifiable.Select(ClarifyQuestion)];
        }

        var individual = unverifiable.Take(CompileOutcome.MaxClarifyQuestions - 1).ToList();
        var rest = unverifiable.Skip(individual.Count).Select(c => $"'{c.Id}'");
        return
        [
            .. individual.Select(ClarifyQuestion),
            $"Criteria {string.Join(", ", rest)} have no executable check. {ClarifyAsk}",
        ];
    }

    private static string ClarifyQuestion(SuccessCriterion criterion)
        => $"Criterion '{criterion.Id}' ({criterion.Description}) has no executable check. {ClarifyAsk}";

    private static ModelRequest BuildRequest(string intent, Ulid runId, IReadOnlyList<string> priorViolations)
    {
        var tools = new[]
        {
            new ToolDefinition(
                Name: CompileContractTool,
                Description: "Emit the task contract draft: a goal plus one or more machine-verifiable success criteria. At least one criterion's check.kind must be exitCode, fileUnchanged, or referenceTests.",
                InputSchema: CompileToolSchema,
                CacheControl: null),
        };

        return new ModelRequest(
            RunId: runId,
            ContractId: Ulid.Empty,
            TaskId: Ulid.Empty,
            StepNumber: 0,
            CallerActorId: CallerActorId,
            ModelProfileRef: "claude-sonnet-4-6",
            SystemPrompt: [new SystemPromptPart(SystemRole, null)],
            Messages: [new Message(MessageRole.User, [new TextBlock(BuildUserPrompt(intent, priorViolations))])],
            Tools: tools,
            MaxOutputTokens: 4096,
            Temperature: 0m,
            StopSequences: [],
            CacheStrategy: CacheStrategy.None,
            ToolChoice: ToolChoice.Required);
    }

    private static string BuildUserPrompt(string intent, IReadOnlyList<string> priorViolations)
    {
        var sb = new StringBuilder();
        sb.Append("Intent:\n").Append(intent).Append('\n');

        if (priorViolations.Count > 0)
        {
            sb.Append("\nYour previous draft was REJECTED for the following reason(s). ")
              .Append("Correct ALL of them in this attempt:\n");
            foreach (var v in priorViolations)
            {
                sb.Append("  - ").Append(v).Append('\n');
            }
        }

        sb.Append("\nCall compile_contract with the goal and success criteria.");
        return sb.ToString();
    }

    // Pulls the compile_contract ToolUseBlock and deserializes its Input into a
    // ContractDraft. A missing tool block or a deserialization failure is a recorded
    // invalid attempt (regenerate), never an unhandled crash.
    private static (ContractDraft Draft, string Violation) TryParseDraft(ModelResponse response)
    {
        var toolUse = response.Content
            .OfType<ToolUseBlock>()
            .FirstOrDefault(t => string.Equals(t.Name, CompileContractTool, StringComparison.Ordinal));

        if (toolUse is null)
        {
            return (null, "model did not call the compile_contract tool");
        }

        try
        {
            var draft = toolUse.Input.Deserialize<ContractDraft>(DraftJsonOptions);
            if (draft is null)
            {
                return (null, "compile_contract input deserialized to null");
            }
            if (draft.SuccessCriteria is null)
            {
                return (null, "compile_contract draft has no successCriteria array");
            }
            if (string.IsNullOrWhiteSpace(draft.Goal))
            {
                return (null, "compile_contract draft has an empty goal");
            }
            if (draft.SuccessCriteria.Any(c => c is null))
            {
                return (null, "compile_contract draft has a null successCriteria entry");
            }
            if (draft.RiskClass is { } riskClass && !Enum.IsDefined(riskClass))
            {
                return (null, $"compile_contract draft has an undefined riskClass ({(int)riskClass}); use low, medium or high");
            }
            return (draft, null);
        }
        catch (JsonException ex)
        {
            return (null, "compile_contract input was not valid ContractDraft JSON: " + ex.Message);
        }
        catch (NotSupportedException ex)
        {
            // System.Text.Json throws NotSupportedException on an unknown polymorphic
            // 'kind' discriminator — treat it as an invalid draft, not a crash.
            return (null, "compile_contract draft carried an unrecognized check kind: " + ex.Message);
        }
    }

    private static List<string> CollectShapeViolations(ContractDraft draft)
    {
        var violations = new List<string>();

        if (draft.SuccessCriteria.Count == 0)
        {
            violations.Add("successCriteria: at least one success criterion is required");
        }

        for (var i = 0; i < draft.SuccessCriteria.Count; i++)
        {
            var crit = draft.SuccessCriteria[i];
            if (string.IsNullOrWhiteSpace(crit.Id))
            {
                violations.Add($"successCriteria[{i}]: id is empty or whitespace");
            }
            if (string.IsNullOrWhiteSpace(crit.Description))
            {
                var locator = string.IsNullOrWhiteSpace(crit.Id) ? i.ToString() : crit.Id;
                violations.Add($"successCriteria[{locator}]: description is empty or whitespace");
            }
        }

        return violations;
    }
}
