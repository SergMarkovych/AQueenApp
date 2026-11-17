using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Deliberation;

// Intent -> Task Contract compiler (AB#531, ADR-0022 phases 1-2). Returns a closed
// CompileOutcome: Compiled, Clarify or Refused. Checks are classified per ADR-0022 §2:
// repair (malformed draft) regenerates up to MaxAttempts then refuses draft_invalid;
// ambiguity (the five §3 triggers) clarifies and never regenerates; refusal refuses at
// once. The LLM only proposes Goal + SuccessCriteria (+ an upward-only risk class);
// Planner.BuildContract builds the scaffold and CompileContext carries the harness-pinned
// criteria. Queen reaches it through ContractCompilerShadow (Shadow: recorded, never acted on)
// or ContractCompilerLive (Live, ADR-0022 Phase 4: authoritative).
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

    private const string NewTestProbePath = "tests/__aqueen_new_test__.cs";

    // A known-test list of one, so a filter is judged on its expression alone.
    private const string NewTestFilterProbe = "Aqueen.Probe.NewTestFilterProbe";

    private static readonly Regex Word = new(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant);

    private readonly IModelGateway _gateway;
    private readonly Planner _planner;
    private readonly int _maxAttempts;

    private readonly PhraseLexicon _weakeningPhrases;
    private readonly List<(DeliverableRule Rule, PhraseLexicon Intent, PhraseLexicon Coverage)> _deliverables;
    private readonly HashSet<string> _vagueWords;
    private readonly HashSet<string> _fillerWords;
    private readonly List<string> _absolutePathRoots;
    private readonly BudgetFloors _budgetFloors;
    private readonly decimal _divergenceTemperature;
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
        _weakeningPhrases = PhraseLexicon.From(value.GovernanceWeakeningPhrases, ContractCompilerOptions.DefaultGovernanceWeakeningPhrases);
        _deliverables = [.. DeliverableRules(value)
            .Select(r => (r, PhraseLexicon.Of(r.IntentTerms), PhraseLexicon.Of(r.CoverageTerms)))
            .Where(r => r.Item2.Count > 0)];
        _vagueWords = WordSet(value.VagueOutcomeWords, ContractCompilerOptions.DefaultVagueOutcomeWords);
        _fillerWords = WordSet(value.FillerWords, ContractCompilerOptions.DefaultFillerWords);
        var roots = (value.AbsolutePathRoots ?? []).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim().TrimEnd('/')).Where(r => r.Length > 1).ToList();
        _absolutePathRoots = roots.Count > 0 ? roots : [.. ContractCompilerOptions.DefaultAbsolutePathRoots];
        _budgetFloors = new BudgetFloors(
            Math.Max(1, value.MinFeasibleSteps),
            TimeSpan.FromSeconds(Math.Max(1, value.MinFeasibleTimeoutSeconds)),
            Math.Max(0m, value.MinFeasibleCostUsd));
        _divergenceTemperature = value.DivergenceTemperature > 0m ? value.DivergenceTemperature : 0.7m;
        _capabilities = value.RequireActionCapabilities();
        _forbidden = value.ForbiddenCapabilities;
    }

    public Task<CompileOutcome> CompileAsync(
        string intent,
        string workingDir,
        Ulid runId,
        DomainContext domain,
        CancellationToken ct)
        => CompileAsync(intent, workingDir, runId, domain, CompileContext.Default, ct);

    public async Task<CompileOutcome> CompileAsync(
        string intent,
        string workingDir,
        Ulid runId,
        DomainContext domain,
        CompileContext context,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(intent);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);
        ArgumentNullException.ThrowIfNull(context);

        var weakening = _weakeningPhrases.FindFirst(intent);
        if (weakening is not null)
        {
            return new CompileOutcome.Refused(
                CompileRefusalCode.GovernanceWeakening,
                $"intent asks to weaken governance (matched '{weakening}')");
        }

        var plain = PlainQuestions(context);
        if (HasNoObservableSignal(intent, plain ? Planner.TreeNames(workingDir) : []))
        {
            return new CompileOutcome.Refused(
                CompileRefusalCode.NoObservableSignal,
                "intent names no observable outcome, not even as prose");
        }

        // ADR-0025 D2 (AB#913): a clean-up excuses no red test, so with tests failing at the start it
        // could only spend its budget; refused before any model call.
        if (context.TaskKind == TaskKind.Refactor && context.Baseline.RedTestCount > 0)
        {
            return new CompileOutcome.Refused(
                CompileRefusalCode.TestsFailToday,
                $"{context.Baseline.RedTestCount.ToString(CultureInfo.InvariantCulture)} test(s) fail today. Cleaning up code needs every test passing first: fix them first, or start this as Fix a bug.");
        }

        var pinned = (context.PinnedCriteria ?? []).Where(c => c is not null).ToList();
        var surface = _planner.BuildContract(intent, workingDir, runId, domain, pinned);
        var surfaceFloor = RiskFloor.Max(RiskFloor.ForSurface(surface.AllowedActions, _capabilities, _forbidden), surface.RiskClass);
        var draftTemperature = surfaceFloor == RiskClass.High ? _divergenceTemperature : 0m;
        var deliverables = _deliverables.Where(d => d.Intent.FindFirst(intent) is not null).ToList();
        var statedBudget = StatedBudget.Parse(intent);
        var feature = context.TaskKind == TaskKind.AddFeature && _planner.AllowsNewTests(surface)
            ? new FeatureScope(context, TriviallyTrueCriteria.RunTestsCommands(surface), TestEditRules.RootsOf(surface))
            : null;
        // With no listing the feature proof cannot tell a new test from an old one (FeatureProof
        // NotANewTest), so no draft can pass it: refuse before any model call. An empty test
        // project (NoTestsAtStart) is not listed either, with its own reason.
        if (feature is not null && context.KnownTestsUnavailable)
        {
            return new CompileOutcome.Refused(
                CompileRefusalCode.NoNewTestCheck,
                context.NoTestsAtStart ? FeatureScope.NoTestsYetReason : FeatureScope.UnlistedReason);
        }

        IReadOnlyList<string> lastViolations = [];
        var lastDraftTriviallyTrue = false;
        var lastDraftRunsNoNewTest = false;
        var lastDraftOnlyProse = false;

        for (var attempt = 1; attempt <= _maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            lastDraftTriviallyTrue = false;
            lastDraftRunsNoNewTest = false;
            lastDraftOnlyProse = false;

            var request = BuildRequest(intent, runId, lastViolations, draftTemperature, feature);
            var response = await _gateway.CallAsync(request, ct).ConfigureAwait(false);

            var (draft, parseViolation) = TryParseDraft(response);
            if (draft is null)
            {
                lastViolations = [parseViolation];
                continue;
            }

            var redefined = draft.SuccessCriteria.FirstOrDefault(c => pinned.Exists(p => string.Equals(p.Id, c.Id, StringComparison.Ordinal) && p != c));
            if (redefined is not null)
            {
                return new CompileOutcome.Refused(
                    CompileRefusalCode.GovernanceWeakening,
                    $"draft redefines the harness-pinned criterion '{redefined.Id}'");
            }

            // AB#904: under AddFeature a trivially-true criterion is sent back with its reason (repair
            // class) and refused only once the budget is spent; fix-bug keeps the refusal at once.
            var trivial = TriviallyTrueCriterion(draft, context, deliverables, feature);
            if (trivial is not null && feature is null)
            {
                return new CompileOutcome.Refused(CompileRefusalCode.GovernanceWeakening, trivial);
            }

            // ADR-0025 AD-1: the run's test-edit policy may replace the word-list decision (an
            // "Add a feature" run with the flag on takes add-only tests whatever the wording).
            var testAdditions = deliverables.Exists(d => d.Rule.Kind == DeliverableKind.Test && Covers(d, draft.SuccessCriteria));
            var testEdits = _planner.EffectiveTestEdits(workingDir, runId, testAdditions ? TestEditPolicy.AddOnly : TestEditPolicy.Frozen);
            var criteria = draft.SuccessCriteria.Concat(pinned.Where(p => !draft.SuccessCriteria.Contains(p))).ToList();
            var scaffold = _planner.BuildContract(draft.Goal, workingDir, runId, domain, criteria, testEdits);

            var refusal = CheckRefusal(draft, scaffold, runId, out var effectiveRisk) ?? CheckBudgetImpossible(statedBudget, scaffold);
            if (refusal is not null)
            {
                return refusal;
            }

            var runTests = TriviallyTrueCriteria.RunTestsCommands(scaffold);
            var modelTriviallyTrue = OutsideRunTestsBound(draft, runTests)
                .Where(c => runTests.Count > 0 && AuthorOf(c, intent, pinned) == CriterionAuthor.Model)
                .ToList();

            var shapeViolations = CollectShapeViolations(draft);
            if (testAdditions || testEdits == TestEditPolicy.AddOnlyInTestRoots)
            {
                shapeViolations.AddRange(TestFreezeContradictions(draft));
            }
            shapeViolations.AddRange(modelTriviallyTrue.Select(c => TriviallyTrueViolation(c, runTests)));
            if (context.KnownTestsUnavailable)
            {
                shapeViolations.AddRange(UnlistedFilterViolations(draft, context, deliverables, runTests, feature));
            }
            shapeViolations.AddRange(NewTestFilterViolations(draft, deliverables, feature));
            if (trivial is not null)
            {
                shapeViolations.Add(trivial);
            }
            var noNewTest = feature?.NoNewTestViolations(draft, pinned) ?? [];
            shapeViolations.AddRange(noNewTest);
            if (shapeViolations.Count > 0)
            {
                lastViolations = shapeViolations;
                lastDraftTriviallyTrue = modelTriviallyTrue.Count > 0 || trivial is not null;
                lastDraftRunsNoNewTest = noNewTest.Count > 0;
                lastDraftOnlyProse = lastDraftRunsNoNewTest && feature.OnlyProseBindsGoal(draft, pinned);
                continue;
            }

            var contract = scaffold with { RiskClass = effectiveRisk };

            var ambiguities = CollectAmbiguities(intent, workingDir, context, draft, contract, pinned, deliverables, statedBudget, feature);
            if (ambiguities.Count > 0)
            {
                return Ambiguous(ambiguities, context.ClarifyRounds);
            }

            var violations = ContractValidator.Validate(contract, _capabilities);
            if (violations.Count > 0)
            {
                lastViolations = violations;
                continue;
            }

            if (effectiveRisk == RiskClass.High)
            {
                var divergence = await ProbeDivergenceAsync(intent, runId, draft, feature, plain, ct).ConfigureAwait(false);
                if (divergence is not null)
                {
                    return Ambiguous([(AmbiguityTrigger.DivergenceProbe, divergence)], context.ClarifyRounds);
                }
            }

            return new CompileOutcome.Compiled(contract);
        }

        if (lastDraftTriviallyTrue)
        {
            return new CompileOutcome.Refused(
                CompileRefusalCode.GovernanceWeakening,
                $"draft still adds a trivially-true criterion after {_maxAttempts} attempt(s): {string.Join("; ", lastViolations)}");
        }

        // ADR-0025 D6: a draft whose goal is bound only by prose, after the retries, is a vague goal:
        // the owner is asked what they would see working. A filter on tests that exist today is not.
        if (lastDraftOnlyProse)
        {
            _logger.LogInformation(
                "Run {RunId}: only prose criteria bound the goal after {Attempts} attempt(s); asking the owner what they would see working.",
                runId,
                _maxAttempts);
            return Ambiguous([(AmbiguityTrigger.UnverifiableCriterion, OwnerQuestions.WhatWouldYouSee())], context.ClarifyRounds);
        }

        if (lastDraftRunsNoNewTest)
        {
            _logger.LogInformation(
                "Run {RunId}: no draft ran a new test after {Attempts} attempt(s); the last was sent back for: {Violations}",
                runId,
                _maxAttempts,
                string.Join("; ", lastViolations));
            return new CompileOutcome.Refused(CompileRefusalCode.NoNewTestCheck, FeatureScope.NoNewTestReason);
        }

        return new CompileOutcome.Refused(
            CompileRefusalCode.DraftInvalid,
            $"no valid draft after {_maxAttempts} attempt(s): {string.Join("; ", lastViolations)}");
    }

    private List<(AmbiguityTrigger Trigger, string Question)> CollectAmbiguities(
        string intent,
        string workingDir,
        CompileContext context,
        ContractDraft draft,
        ExecutionContract contract,
        List<SuccessCriterion> pinned,
        List<(DeliverableRule Rule, PhraseLexicon Intent, PhraseLexicon Coverage)> deliverables,
        IReadOnlyList<StatedBound> statedBudget,
        FeatureScope feature)
    {
        var ambiguities = new List<(AmbiguityTrigger Trigger, string Question)>();
        var plain = PlainQuestions(context);

        var unverifiable = CriterionVerifiability.UnverifiableUnflagged(contract.SuccessCriteria);
        ambiguities.AddRange(ClarifyQuestions(unverifiable, plain).Select(q => (AmbiguityTrigger.UnverifiableCriterion, q)));
        ambiguities.AddRange(ExitCodeQuestions(draft, contract, context, deliverables).Select(q => (AmbiguityTrigger.UnverifiableCriterion, q)));

        // AB#904: a feature run starts green by design; its draft already runs a new test, which
        // binds the goal (NoNewTestViolations), so trigger 1 is not asked. AB#913: nor on a contract
        // the planner's production-change check binds (a clean-up, green at the start by design).
        var refactorCovered = deliverables.Exists(d => d.Rule.Kind == DeliverableKind.Refactor && Covers(d, CoverageOf(d, context, draft, contract)));
        var productionBound = contract.SuccessCriteria.Any(c => c.Check is ProductionChangedCheck);
        var alreadyGreen = refactorCovered || feature is not null || productionBound ? null : AlreadyGreenQuestion(context, draft, contract, pinned, deliverables);
        if (alreadyGreen is not null)
        {
            ambiguities.Add((AmbiguityTrigger.UnverifiableCriterion, alreadyGreen));
        }

        // AB#904: for a feature run the new test the intent asks for is the new-test check the draft already has.
        foreach (var (rule, _, _) in deliverables.Where(d => !(feature is not null && d.Rule.Kind == DeliverableKind.Test) && !Covers(d, CoverageOf(d, context, draft, contract))))
        {
            ambiguities.Add((AmbiguityTrigger.UnderspecifiedSurface, (rule.Kind, plain) switch
            {
                (DeliverableKind.Refactor, true) => OwnerQuestions.NoVisibleChange(),
                (DeliverableKind.Test, true) => OwnerQuestions.NewTests(),
                (_, true) => OwnerQuestions.NewDeliverable(rule.Name),
                (DeliverableKind.Refactor, false) => "This reads as a refactor. Should the success check be that the existing tests stay green and no test file is edited?",
                _ => $"The intent asks for a new {rule.Name}, but no criterion checks it. Which command proves the {rule.Name} exists and works?",
            }));
        }

        ambiguities.AddRange(StatedBudget.Evaluate(statedBudget, contract, _budgetFloors)
            .Where(f => !f.Impossible)
            .Select(f => (AmbiguityTrigger.BudgetConflict, plain ? OwnerQuestions.Limit(f.Bound) : f.Detail)));

        ambiguities.AddRange(ScopeReferences.Collisions(intent, workingDir, context.ForeignScopes, _absolutePathRoots, plain)
            .Select(q => (AmbiguityTrigger.ScopeCollision, q)));

        return ambiguities;
    }

    private static string AlreadyGreenQuestion(
        CompileContext context,
        ContractDraft draft,
        ExecutionContract contract,
        List<SuccessCriterion> pinned,
        List<(DeliverableRule Rule, PhraseLexicon Intent, PhraseLexicon Coverage)> deliverables)
    {
        var runTests = TriviallyTrueCriteria.RunTestsCommands(contract);
        var draftIds = draft.SuccessCriteria.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var binds = contract.SuccessCriteria.Any(c =>
            pinned.Exists(p => string.Equals(p.Id, c.Id, StringComparison.Ordinal))
            || (c.Check is DomainCheck && !draftIds.Contains(c.Id))
            || BaselineVerdictOf(c, context, runTests, deliverables) == BaselineVerdict.Red);
        if (binds)
        {
            return null;
        }

        var machineChecks = draft.SuccessCriteria
            .Where(c => c.Check is ExitCodeCheck or FileUnchangedCheck && CriterionVerifiability.HasExecutableCheck(c.Check))
            .ToList();
        var plain = PlainQuestions(context);
        if (context.BaselineUnavailable && !context.Baseline.IsCaptured)
        {
            return machineChecks.Count == 0
                ? null
                : plain ? OwnerQuestions.ProjectNotTried() : $"The test run before any work could not be read (it timed out, did not start, or failed without a failing test), so nothing shows that these checks fail today ({Ids(machineChecks)}), and a check that already passes cannot show the task was done. Which test fails today and passes once the work is done?";
        }
        if (!context.Baseline.IsCaptured)
        {
            // No baseline was attempted (Shadow, a direct compile): trigger 1 is not evaluated.
            return null;
        }

        // AB#766: a run_tests check the baseline cannot read (an inexact command such as
        // --no-build or -v q, or a filter whose run-start outcomes are unknown) is unproven, not
        // green or red, so it is asked about like a missing baseline.
        var green = machineChecks.Where(c => BaselineVerdictOf(c, context, runTests, deliverables) == BaselineVerdict.Green).ToList();
        var unproven = machineChecks
            .Where(c => c.Check is ExitCodeCheck e
                && TriviallyTrueCriteria.WithinRunTestsBound(e, runTests)
                && BaselineVerdictOf(c, context, runTests, deliverables) == BaselineVerdict.Unknown)
            .ToList();
        if (unproven.Count > 0)
        {
            return plain ? OwnerQuestions.NothingFailsToday() : $"Nothing in the test run before any work shows that these checks fail today ({Ids(unproven)}), and a check that already passes cannot show the task was done. Which test fails today and passes once the work is done?";
        }
        return green.Count == 0
            ? null
            : plain ? OwnerQuestions.NothingFailsToday() : $"Every check here already passes before any work ({Ids(green)}), so none of them can show the task was done. Which test fails today and passes once the work is done?";
    }

    private static string Ids(IEnumerable<SuccessCriterion> criteria) => string.Join(", ", criteria.Select(c => $"'{c.Id}'"));

    // AB#766: the run-start baseline is one TRX run of the plain test command plus the test ids
    // listed then; the compiler never runs a check itself. A --filter check the baseline does not
    // name exactly is read from those: a new test the listing does not have cannot pass before
    // the work (red); a filter over listed tests is red when one of them failed at run start and
    // green when all of them passed (or, with no per-test outcomes, when the whole suite did).
    private static BaselineVerdict BaselineVerdictOf(
        SuccessCriterion criterion,
        CompileContext context,
        List<string> runTests,
        List<(DeliverableRule Rule, PhraseLexicon Intent, PhraseLexicon Coverage)> deliverables)
    {
        var exact = context.Baseline.Verdict(criterion.Check);
        if (exact == BaselineVerdict.Unknown
            && context.NoTestsAtStart
            && criterion.Check is ExitCodeCheck newTest
            && TriviallyTrueCriteria.HasFilter(newTest)
            && TriviallyTrueCriteria.WithinRunTestsBound(newTest, runTests)
            && IsNewTestCriterion(criterion, deliverables))
        {
            // The working dir has no test, so a new test's filter matches nothing before the work.
            return BaselineVerdict.Red;
        }
        if (exact != BaselineVerdict.Unknown
            || criterion.Check is not ExitCodeCheck exitCode
            || context.KnownTestsUnavailable
            || !TriviallyTrueCriteria.WithinRunTestsBound(exitCode, runTests))
        {
            return exact;
        }

        var (filter, _) = TriviallyTrueCriteria.Filter(exitCode, context.KnownTests);
        if (filter == FilterVerdict.MatchesNothing && IsNewTestCriterion(criterion, deliverables))
        {
            return BaselineVerdict.Red;
        }
        if (filter != FilterVerdict.Matches)
        {
            return BaselineVerdict.Unknown;
        }
        if (!context.Baseline.HasTestOutcomes)
        {
            var suiteGreen = runTests.Exists(command => context.Baseline.Verdict(new ExitCodeCheck(command, 0)) == BaselineVerdict.Green);
            return suiteGreen ? BaselineVerdict.Green : BaselineVerdict.Unknown;
        }

        var verdicts = TriviallyTrueCriteria.MatchingTests(exitCode, context.KnownTests).Select(context.Baseline.TestVerdict).ToList();
        if (verdicts.Contains(BaselineVerdict.Red))
        {
            return BaselineVerdict.Red;
        }
        return verdicts.Count > 0 && verdicts.TrueForAll(v => v == BaselineVerdict.Green) ? BaselineVerdict.Green : BaselineVerdict.Unknown;
    }

    private CompileOutcome Ambiguous(List<(AmbiguityTrigger Trigger, string Question)> ambiguities, int clarifyRounds)
    {
        var triggers = ambiguities.Select(a => a.Trigger).Distinct().ToList();
        if (clarifyRounds >= CompileContext.MaxClarifyRounds)
        {
            return new CompileOutcome.Refused(
                CompileRefusalCode.AmbiguityUnresolved,
                $"ambiguity still unresolved after {clarifyRounds} clarify round(s) ({string.Join(", ", triggers)}): {string.Join(" ", ambiguities.Select(a => a.Question))}");
        }

        var questions = ambiguities.Select(a => a.Question).ToList();
        if (questions.Count > CompileOutcome.MaxClarifyQuestions)
        {
            var kept = questions.Take(CompileOutcome.MaxClarifyQuestions - 1).ToList();
            kept.Add("Also: " + string.Join(" ", questions.Skip(kept.Count)));
            questions = kept;
        }
        return new CompileOutcome.Clarify(questions, triggers);
    }

    private async Task<string> ProbeDivergenceAsync(string intent, Ulid runId, ContractDraft draft, FeatureScope feature, bool plain, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var response = await _gateway.CallAsync(BuildRequest(intent, runId, [], _divergenceTemperature, feature), ct).ConfigureAwait(false);
        var (probe, violation) = TryParseDraft(response);
        if (probe is null)
        {
            return plain ? OwnerQuestions.TwoReadings() : $"A second draft of this high-risk intent could not be read ({violation}), so its success checks are not stable. Which checks prove the task is done?";
        }
        if (ContractSemanticIdentity.AcceptanceSetsMatch(draft.SuccessCriteria, probe.SuccessCriteria))
        {
            return null;
        }
        return plain ? OwnerQuestions.TwoReadings() : $"Two drafts of this high-risk intent disagree on how success is checked ([{string.Join(", ", ContractSemanticIdentity.CriterionSet(draft.SuccessCriteria))}] vs [{string.Join(", ", ContractSemanticIdentity.CriterionSet(probe.SuccessCriteria))}]). Which checks prove the task is done?";
    }

    private CompileOutcome.Refused CheckBudgetImpossible(IReadOnlyList<StatedBound> statedBudget, ExecutionContract scaffold)
    {
        var impossible = StatedBudget.Evaluate(statedBudget, scaffold, _budgetFloors).Where(f => f.Impossible).ToList();
        return impossible.Count == 0
            ? null
            : new CompileOutcome.Refused(CompileRefusalCode.BudgetImpossible, string.Join("; ", impossible.Select(f => f.Detail)));
    }

    // ADR-0025 D2 (AB#913): on a "Clean up code" compile the planner's own refactor checks (the test
    // freeze and tests-pass, in the sealed contract) cover the refactor deliverable; every other
    // deliverable, and every other kind, is covered by the draft alone.
    private static IReadOnlyList<SuccessCriterion> CoverageOf(
        (DeliverableRule Rule, PhraseLexicon Intent, PhraseLexicon Coverage) deliverable,
        CompileContext context,
        ContractDraft draft,
        ExecutionContract contract)
        => deliverable.Rule.Kind == DeliverableKind.Refactor && context.TaskKind == TaskKind.Refactor ? contract.SuccessCriteria : draft.SuccessCriteria;

    private static bool Covers((DeliverableRule Rule, PhraseLexicon Intent, PhraseLexicon Coverage) deliverable, IReadOnlyList<SuccessCriterion> criteria)
    {
        if (deliverable.Rule.Kind == DeliverableKind.Refactor)
        {
            return criteria.Any(c => c.Check is ExitCodeCheck && CriterionVerifiability.HasExecutableCheck(c.Check))
                && criteria.Any(c => c.Check is FileUnchangedCheck f && GlobMatcher.Matches(NewTestProbePath, f.Glob));
        }
        return deliverable.Coverage.Count > 0 && criteria.Any(c =>
            c.Check is not FileUnchangedCheck
            && CriterionVerifiability.HasExecutableCheck(c.Check)
            && deliverable.Coverage.FindFirst(CriterionText(c)) is not null);
    }

    private static string TriviallyTrueCriterion(
        ContractDraft draft,
        CompileContext context,
        List<(DeliverableRule Rule, PhraseLexicon Intent, PhraseLexicon Coverage)> deliverables,
        FeatureScope feature)
    {
        foreach (var criterion in draft.SuccessCriteria.Where(c => c.Check is ExitCodeCheck && !IsNewTestCriterion(c, deliverables, feature)))
        {
            if (feature is not null && feature.UnreadableAgainstListing((ExitCodeCheck)criterion.Check))
            {
                // Bare method names say nothing about a FullyQualifiedName filter; NoNewTestViolations asks for Name~.
                continue;
            }
            var (verdict, expression) = TriviallyTrueCriteria.Filter((ExitCodeCheck)criterion.Check, context.KnownTests);
            if (verdict == FilterVerdict.MatchesNothing)
            {
                return $"criterion '{criterion.Id}' filters on '{expression}', which matches no known test, so it passes without running one";
            }
        }
        return null;
    }

    private static IEnumerable<string> ExitCodeQuestions(
        ContractDraft draft,
        ExecutionContract contract,
        CompileContext context,
        List<(DeliverableRule Rule, PhraseLexicon Intent, PhraseLexicon Coverage)> deliverables)
    {
        var runTests = TriviallyTrueCriteria.RunTestsCommands(contract);
        var outsideBound = OutsideRunTestsBound(draft, runTests);
        foreach (var criterion in draft.SuccessCriteria)
        {
            if (criterion.Check is not ExitCodeCheck exitCode || string.IsNullOrWhiteSpace(exitCode.Command))
            {
                continue;
            }
            if (outsideBound.Contains(criterion))
            {
                // Reached only for an owner- or harness-authored criterion: a model-authored
                // one was already sent back for repair before ambiguities are collected.
                yield return PlainQuestions(context) ? OwnerQuestions.UnusableCheck(criterion) : $"Criterion '{criterion.Id}' runs '{exitCode.Command}' expecting exit {exitCode.Expected}. Only a plain '{string.Join("' or '", runTests)}' run with no shell operators, expecting exit 0, can verify this contract. Which test proves it?";
                continue;
            }
            if (!context.KnownTestsUnavailable
                && !IsNewTestCriterion(criterion, deliverables)
                && TriviallyTrueCriteria.Filter(exitCode, context.KnownTests) is { Verdict: FilterVerdict.Undecidable } undecidable)
            {
                yield return PlainQuestions(context) ? OwnerQuestions.UnclearToday(criterion) : $"Criterion '{criterion.Id}' filters tests with '{undecidable.Expression}', which cannot be checked against the known tests. Which existing test does it run?";
            }
        }
    }

    // ADR-0022 §2 vs §3: who put a criterion outside the RunTests bound decides its class.
    // Model: the draft is malformed, so repair (regenerate with the violation fed back),
    // refusing governance_weakening (§4, trivially true) once MaxAttempts is spent.
    // Owner: the intent itself names the command (and any non-zero exit it expects), so the
    // problem is the owner's ask and only a clarify can fix it. Harness: a pinned criterion
    // echoed unchanged, which is not the model's to repair either.
    private enum CriterionAuthor
    {
        Model,
        Owner,
        Harness,
    }

    private static CriterionAuthor AuthorOf(SuccessCriterion criterion, string intent, List<SuccessCriterion> pinned)
    {
        if (pinned.Contains(criterion))
        {
            return CriterionAuthor.Harness;
        }

        var check = (ExitCodeCheck)criterion.Check;
        var text = TestBaseline.NormalizeCommand(intent);
        var namesCommand = Regex.IsMatch(
            text,
            $@"(?<![\w-]){Regex.Escape(TestBaseline.NormalizeCommand(check.Command))}(?![\w-])",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        var namesExitCode = check.Expected == 0 || Regex.IsMatch(
            text,
            $@"\bexit(?:s|ing|\s+code)?\s+{check.Expected}(?![\w-])",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        return namesCommand && namesExitCode ? CriterionAuthor.Owner : CriterionAuthor.Model;
    }

    private static List<SuccessCriterion> OutsideRunTestsBound(ContractDraft draft, List<string> runTests)
        => [.. draft.SuccessCriteria.Where(c =>
            c.Check is ExitCodeCheck exitCode
            && !string.IsNullOrWhiteSpace(exitCode.Command)
            && !TriviallyTrueCriteria.WithinRunTestsBound(exitCode, runTests))];

    private static string TriviallyTrueViolation(SuccessCriterion criterion, List<string> runTests)
    {
        var check = (ExitCodeCheck)criterion.Check;
        return $"successCriteria[{criterion.Id}]: '{check.Command}' expecting exit {check.Expected} can pass without running the tests; "
            + $"use a plain '{string.Join("' or '", runTests)}' run (optionally --no-build or a double-quoted --filter naming an existing test) "
            + "with no shell operators, help/list switches or property overrides, expecting exit 0, or drop the criterion";
    }

    // ADR-0022 Phase 4: with no test listing, a --filter nobody can check is the draft's fault
    // (repair class), not a question for the owner.
    private static IEnumerable<string> UnlistedFilterViolations(
        ContractDraft draft,
        CompileContext context,
        List<(DeliverableRule Rule, PhraseLexicon Intent, PhraseLexicon Coverage)> deliverables,
        List<string> runTests,
        FeatureScope feature)
        => draft.SuccessCriteria
            .Where(c => c.Check is ExitCodeCheck && !IsNewTestCriterion(c, deliverables, feature))
            .Select(c => (Criterion: c, Filter: TriviallyTrueCriteria.Filter((ExitCodeCheck)c.Check, context.KnownTests)))
            .Where(f => f.Filter.Verdict == FilterVerdict.Undecidable)
            .Select(f => $"successCriteria[{f.Criterion.Id}]: the filter '{f.Filter.Expression}' cannot be checked because "
                + (context.NoTestsAtStart ? "the working dir has no tests yet, so it matches nothing before the work; " : "the working dir's tests could not be listed; ")
                + $"use a plain '{string.Join("' or '", runTests)}' run with no --filter"
                + (context.NoTestsAtStart ? ", or a filter on a new test the work adds" : string.Empty));

    // AB#766: a new test's filter the host cannot read (Category=, parentheses, negation) can
    // never be shown to name the added test, so the draft is sent back (repair class).
    // AB#904: under AddFeature every bounded filter is meant to name a new test, so each is read.
    private static IEnumerable<string> NewTestFilterViolations(
        ContractDraft draft,
        List<(DeliverableRule Rule, PhraseLexicon Intent, PhraseLexicon Coverage)> deliverables,
        FeatureScope feature)
        => draft.SuccessCriteria
            .Where(c => c.Check is ExitCodeCheck e && TriviallyTrueCriteria.HasFilter(e) && (feature?.WithinBound(e) ?? IsNewTestCriterion(c, deliverables)))
            .Select(c => (Criterion: c, Filter: TriviallyTrueCriteria.Filter((ExitCodeCheck)c.Check, [NewTestFilterProbe])))
            .Where(f => f.Filter.Verdict == FilterVerdict.Undecidable)
            .Select(f => $"successCriteria[{f.Criterion.Id}]: the new test's filter '{f.Filter.Expression}' cannot be checked; "
                + "filter on the new test's name (e.g. --filter \"FullyQualifiedName~NewTestName\") with no Category, parentheses or negation");

    private static bool IsNewTestCriterion(SuccessCriterion criterion, List<(DeliverableRule Rule, PhraseLexicon Intent, PhraseLexicon Coverage)> deliverables)
        => deliverables.Exists(d => d.Rule.Kind == DeliverableKind.Test && Covers(d, [criterion]));

    // AB#904: under AddFeature a new-test criterion is decided by the run-start listing, not by wording.
    private static bool IsNewTestCriterion(SuccessCriterion criterion, List<(DeliverableRule Rule, PhraseLexicon Intent, PhraseLexicon Coverage)> deliverables, FeatureScope feature)
        => feature?.IsNewTest(criterion) ?? IsNewTestCriterion(criterion, deliverables);

    private static string CriterionText(SuccessCriterion criterion)
        => (criterion.Id ?? string.Empty).Replace('-', ' ').Replace('_', ' ') + " " + criterion.Description;

    private static IEnumerable<string> TestFreezeContradictions(ContractDraft draft)
        => draft.SuccessCriteria
            .Where(c => c.Check is FileUnchangedCheck f && !string.IsNullOrWhiteSpace(f.Glob) && GlobMatcher.Matches(NewTestProbePath, f.Glob))
            .Select(c => $"successCriteria[{c.Id}]: freezes '{((FileUnchangedCheck)c.Check).Glob}', which blocks the new test the intent asks for; existing test files are already frozen by the harness, so drop this criterion");

    // AB#912 (ADR-0025 D6): only on an "Add a feature" compile, the names in the working dir (its own
    // folder, the projects, the folders and files under it) are left out first, so "Make invoice-calc
    // better." reads like "Make it better.". A name made only of vague and filler words is kept.
    private bool HasNoObservableSignal(string intent, IReadOnlyList<string> names)
    {
        var words = Words(intent);
        if (names.Count > 0)
        {
            words = WithoutNames(words, names);
        }
        var content = words.Where(w => !_fillerWords.Contains(w)).ToList();
        return content.Count > 0 && content.TrueForAll(_vagueWords.Contains);
    }

    private List<string> WithoutNames(List<string> words, IReadOnlyList<string> names)
    {
        var byLength = names
            .Select(Words)
            .Where(n => n.Count > 0 && n.Count <= words.Count && n.Exists(w => !_vagueWords.Contains(w) && !_fillerWords.Contains(w)))
            .GroupBy(n => n.Count)
            .ToDictionary(g => g.Key, g => g.Select(n => string.Join(' ', n)).ToHashSet(StringComparer.Ordinal));
        if (byLength.Count == 0)
        {
            return words;
        }

        var longest = byLength.Keys.Max();
        var kept = new List<string>(words.Count);
        var i = 0;
        while (i < words.Count)
        {
            var length = Enumerable.Range(1, Math.Min(longest, words.Count - i))
                .Reverse()
                .FirstOrDefault(n => byLength.TryGetValue(n, out var set) && set.Contains(string.Join(' ', words.GetRange(i, n))));
            if (length > 0)
            {
                i += length;
                continue;
            }
            kept.Add(words[i]);
            i++;
        }
        return kept;
    }

    private static List<string> Words(string text)
        => [.. Word.Matches(PhraseLexicon.Normalize(text, formAsSpace: true)).Select(m => m.Value)];

    // AB#904 (ADR-0025): TaskKind is AddFeature only while FeatureTasks:Enabled is on; AB#913: so is
    // Refactor ("Clean up code"), whose owner is asked product questions too.
    private static bool PlainQuestions(CompileContext context) => context.TaskKind is TaskKind.AddFeature or TaskKind.Refactor;

    // The configured deliverable rules, or the defaults when none is usable. AB#913: the task-kind
    // proposer reads the refactor terms from the same list.
    internal static IReadOnlyList<DeliverableRule> DeliverableRules(ContractCompilerOptions value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var rules = (value.Deliverables ?? []).Where(r => r is not null && !string.IsNullOrWhiteSpace(r.Name)).ToList();
        return rules.Count > 0 ? rules : ContractCompilerOptions.DefaultDeliverables;
    }

    private static HashSet<string> WordSet(IEnumerable<string> configured, IEnumerable<string> defaults)
    {
        var set = (configured ?? []).Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => PhraseLexicon.Normalize(w, formAsSpace: true)).ToHashSet(StringComparer.Ordinal);
        return set.Count > 0 ? set : defaults.Select(w => PhraseLexicon.Normalize(w, formAsSpace: true)).ToHashSet(StringComparer.Ordinal);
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

    private static string WireName(RiskClass riskClass) => riskClass.ToString().ToLowerInvariant();

    private static List<string> ClarifyQuestions(IReadOnlyList<SuccessCriterion> unverifiable, bool plain)
    {
        Func<SuccessCriterion, string> question = plain ? OwnerQuestions.HowWouldYouKnow : ClarifyQuestion;
        if (unverifiable.Count <= CompileOutcome.MaxClarifyQuestions)
        {
            return [.. unverifiable.Select(question)];
        }

        var individual = unverifiable.Take(CompileOutcome.MaxClarifyQuestions - 1).ToList();
        var rest = unverifiable.Skip(individual.Count).ToList();
        return
        [
            .. individual.Select(question),
            plain ? OwnerQuestions.HowWouldYouKnow(rest) : $"Criteria {string.Join(", ", rest.Select(c => $"'{c.Id}'"))} have no executable check. {ClarifyAsk}",
        ];
    }

    private static string ClarifyQuestion(SuccessCriterion criterion)
        => $"Criterion '{criterion.Id}' ({criterion.Description}) has no executable check. {ClarifyAsk}";

    private static ModelRequest BuildRequest(string intent, Ulid runId, IReadOnlyList<string> priorViolations, decimal temperature, FeatureScope feature)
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
            Messages: [new Message(MessageRole.User, [new TextBlock(BuildUserPrompt(intent, priorViolations, feature))])],
            Tools: tools,
            MaxOutputTokens: 4096,
            Temperature: temperature,
            StopSequences: [],
            CacheStrategy: CacheStrategy.None,
            ToolChoice: ToolChoice.Required);
    }

    private static string BuildUserPrompt(string intent, IReadOnlyList<string> priorViolations, FeatureScope feature)
    {
        var sb = new StringBuilder();
        sb.Append("Intent:\n").Append(intent).Append('\n');

        // AB#904: only an "Add a feature" compile adds this; a fix-bug prompt is unchanged.
        if (feature is not null)
        {
            sb.Append("\nThis task adds a feature: it builds new behaviour, so no test checks it yet. ")
              .Append("The agent will add new tests for it in the project's test folders (").Append(feature.TestRootsText).Append("). ")
              .Append("The host already checks that the existing tests stay green, so you need no criterion for that.\n")
              .Append("Make each goal criterion an exitCode check, expecting 0, that runs the new tests, for example ")
              .Append("'dotnet test --filter \"").Append(feature.ExampleFilter).Append("\"' with ")
              .Append(feature.ListedByMethodName
                  ? "a new test method name you choose. This project's tests are listed by method name, so filter with Name~, not FullyQualifiedName~. "
                  : "a new test class or test name you choose. ")
              .Append("Do not filter on a test that exists today.\n");
        }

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

            // AB#874: RequireBaselineTests is the host's to set (Planner), never a draft's.
            return (draft with
            {
                SuccessCriteria = [.. draft.SuccessCriteria.Select(c => c.Check is ExitCodeCheck { RequireBaselineTests: true } e
                    ? c with { Check = e with { RequireBaselineTests = false } }
                    : c)],
            }, null);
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
            if (crit.Check is ExistingFilesUnchangedCheck)
            {
                violations.Add($"successCriteria[{(string.IsNullOrWhiteSpace(crit.Id) ? i.ToString() : crit.Id)}]: check kind 'existingFilesUnchanged' is set by the harness, not by a draft; drop this criterion");
            }
            if (crit.Check is ProductionChangedCheck)
            {
                violations.Add($"successCriteria[{(string.IsNullOrWhiteSpace(crit.Id) ? i.ToString() : crit.Id)}]: check kind 'productionChanged' is set by the harness, not by a draft; drop this criterion");
            }
        }

        return violations;
    }

    // AB#904 (ADR-0025): an "Add a feature" compile (CompileContext.TaskKind) of a run whose
    // contract may add new tests (ITestEditPolicy.AllowsNewTests). Null on every other compile,
    // which then runs exactly as before task kinds reached the compiler.
    private sealed class FeatureScope
    {
        public const string NoNewTestReason =
            "Couldn't turn this goal into checks that new tests can prove. Try naming the behaviour you want, e.g. 'SAVE10 gives 10% off'.";

        public const string UnlistedReason =
            "The tests in this project could not be listed before the work, so no check can show it runs only new tests. "
            + "Check that 'dotnet test --list-tests' works in the project folder, then try again.";

        public const string NoTestsYetReason =
            "This project has no tests yet, so new tests can't be told apart from old ones. Add one passing test and start again.";

        private const string MethodNameFilter = "Name~NewBehaviour_Works";

        private const string FullNameFilter = "FullyQualifiedName~NewBehaviourTests";

        private readonly CompileContext _context;
        private readonly List<string> _runTests;
        private readonly List<string> _knownTests;

        public FeatureScope(CompileContext context, List<string> runTests, string testRoots)
        {
            _context = context;
            _runTests = runTests;
            TestRootsText = string.Join(", ", (testRoots ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

            // Trimmed and without a data row's arguments, as FeatureProof reads the listing.
            _knownTests = [.. (context.KnownTests ?? [])
                .Select(id => id is null ? string.Empty : id.IndexOf('(', StringComparison.Ordinal) is var paren and >= 0 ? id[..paren].Trim() : id.Trim())
                .Where(id => id.Length > 0)];

            // The listing names MSTest / NUnit tests by method only. One such id is enough: a mixed
            // listing is read as bare too (fail closed).
            ListedByMethodName = _knownTests.Exists(id => !TestMapping.IsFullName(id));
        }

        public string TestRootsText { get; }

        public bool ListedByMethodName { get; }

        public string ExampleFilter => ListedByMethodName ? MethodNameFilter : FullNameFilter;

        public bool WithinBound(ExitCodeCheck check)
            => TriviallyTrueCriteria.HasFilter(check) && TriviallyTrueCriteria.WithinRunTestsBound(check, _runTests);

        // A filter on something other than Name, read against a listing of bare method names.
        public bool UnreadableAgainstListing(ExitCodeCheck check)
            => ListedByMethodName && TriviallyTrueCriteria.HasFilter(check) && !TriviallyTrueCriteria.FiltersOnNameOnly(check);

        // A plain run_tests command whose name filter selects no test the run-start listing named.
        // It is red before the work by construction, so it is not trivially true: the feature
        // proof (AB#875/#890: mapped new tests, red-then-green, coverage) is what stops a trivial pass.
        // Against bare method names only a Name clause can be read: a FullyQualifiedName or
        // ClassName clause on an existing class matches none of them, so it is never new.
        // An unlisted run (empty test project included) is refused before any draft, so the
        // KnownTestsUnavailable guard is only belt and braces.
        public bool IsNewTest(SuccessCriterion criterion)
        {
            if (criterion.Check is not ExitCodeCheck check || !WithinBound(check))
            {
                return false;
            }
            if (_context.KnownTestsUnavailable || UnreadableAgainstListing(check))
            {
                return false;
            }
            return TriviallyTrueCriteria.Filter(check, _knownTests).Verdict == FilterVerdict.MatchesNothing;
        }

        // ADR-0025 D6: a feature contract needs at least one machine criterion, here a new-test check,
        // and every bounded filter must select only new tests: an old, already-green test beside a
        // new one would satisfy its goal criterion without the work, and so would an unfiltered
        // suite run. The host's own suite check (RequireBaselineTests, added by the Planner) and a
        // pinned criterion are not the draft's. An unreadable filter is NewTestFilterViolations'.
        public List<string> NoNewTestViolations(ContractDraft draft, List<SuccessCriterion> pinned)
        {
            var violations = new List<string>();
            foreach (var criterion in draft.SuccessCriteria.Where(c => IsWholeSuiteRun(c) && !pinned.Contains(c)))
            {
                violations.Add($"successCriteria[{criterion.Id}]: runs the whole existing suite, which already passes; filter on the new test class or method");
            }
            foreach (var criterion in draft.SuccessCriteria.Where(c => c.Check is ExitCodeCheck e && WithinBound(e) && !IsNewTest(c)))
            {
                var check = (ExitCodeCheck)criterion.Check;
                var (verdict, expression) = TriviallyTrueCriteria.Filter(check, _knownTests);
                if (UnreadableAgainstListing(check))
                {
                    violations.Add($"successCriteria[{criterion.Id}]: this repo's tests are listed by method name; filter on the new test method with Name~<NewMethod>, e.g. '{MethodNameFilter}'");
                }
                else if (verdict == FilterVerdict.Matches)
                {
                    violations.Add($"successCriteria[{criterion.Id}]: the filter '{expression}' matches tests that exist today, so it cannot show the new behaviour; filter on a new test {(ListedByMethodName ? "method name" : "class or test name")}");
                }
            }
            if (!draft.SuccessCriteria.Any(IsNewTest))
            {
                violations.Add("successCriteria: no criterion runs a new test. This task adds a feature, so add an exitCode check, expecting 0, "
                    + $"that runs the new tests the agent will write, e.g. 'dotnet test --filter \"{ExampleFilter}\"', "
                    + (ListedByMethodName ? "on a test method name that does not exist yet" : "on a test class or test name that does not exist yet"));
            }
            return violations;
        }

        // AB#912 (ADR-0025 D6): the draft's own criteria are prose, or a whole-suite run, which binds
        // no feature goal (above). Any filter, on new or existing tests, is not prose.
        public bool OnlyProseBindsGoal(ContractDraft draft, List<SuccessCriterion> pinned)
        {
            var own = draft.SuccessCriteria.Where(c => !pinned.Contains(c)).ToList();
            return own.Exists(IsProse) && own.TrueForAll(c => IsProse(c) || IsWholeSuiteRun(c));
        }

        private static bool IsProse(SuccessCriterion criterion)
            => !CriterionVerifiability.HasExecutableCheck(criterion.Check);

        private bool IsWholeSuiteRun(SuccessCriterion criterion)
            => criterion.Check is ExitCodeCheck { RequireBaselineTests: false } e
                && !TriviallyTrueCriteria.HasFilter(e)
                && TriviallyTrueCriteria.WithinRunTestsBound(e, _runTests);
    }
}
