# ADR 0009 — Semantic quality grading beside the mechanical Critic

- Status: **Proposed** (design only — no code yet; tracked as AB#22)
- Date: 2026-05-17
- Deciders: Serg
- Relates to: [ADR-0007](0007-ollama-as-optional-provider.md), [ADR-0008](0008-llama-cpp-as-third-provider.md), session log `docs/session-2026-05-16-llamacpp-integration.md` open item #5, AB#6 / `docs/05-progress.md` "Honest caveats"

## Context

AQueen's run verdict is currently 2-bit: `dotnet test exit 0` (`Critic.cs:109-127` `ComputeFloor`) plus `tests/**` unchanged. The mechanical floor is then optionally observed-but-not-promoted-down-from by an LLM Critic that narrates the ledger (`Critic.cs:59-107`).

The AB#6 n=5 multi-trial bench (`docs/05-progress.md` 2026-05-17 section) surfaced a class of false-negative-on-quality cases: bartowski qwen2.5-coder-7b passed exactly 1/5 trials per fixture across the board, and there is no signal in the audit whether those passes were genuine fixes or test-set-satisfying-but-incomplete refactors. The "Honest caveats" subsection explicitly named the gap:

> A model that adds `Total` as an alias to `ComputeTotal` (without fixing the internal `Receipt` call) might pass tests in some scenarios but leave a broken refactor. The mechanical `dotnet test exit 0` check doesn't catch that.

A semantic-correctness layer is needed to flag suspect passes. It must NOT replace the mechanical floor (which stays authoritative for Pass/Fail) and must NOT block runs (purely observational).

A complication: the existing Critic LLM has a documented confabulation history. `Critic.cs:131-135` records the 2026-05-17 incident where two of two successful Critic runs invented a `Fail` verdict on a `Pass` floor with hallucinated reasoning. The fix at `Critic.cs:136-144` clamps `Pass→Fail` LLM verdicts down to `Concerns`. The lesson: enriching the Critic prompt with more context risks more confabulation, not less.

## Decision

Add a new `SemanticGrader` role that runs after Critic, judges the working-directory diff produced during the run, and emits a separate `SemanticGrade ∈ {Pass, Concerns}` field on the `Outcome`. The mechanical floor and the existing Critic stay unchanged. The grader cannot promote to Fail.

Rejected alternatives are listed under **Alternatives considered**.

## Consequences

**Positive:**
- Surfaces "test-set-satisfying but semantically incomplete" cases that the bench cannot currently flag.
- Keeps the Critic's narrative review focused on trajectory (which it already does well) — separation of concerns.
- Reuses existing infrastructure: `IModelGateway`, `ToolDefinition` schema, response-parsing patterns from `Critic.cs:146-182`.
- Eval-pipeline-friendly: a single new field on `Outcome` cross-tabbed against `criticVerdict` and `outcome.result` in the analyzer.

**Negative:**
- Doubles the post-run gateway cost (Critic call + SemanticGrader call). For local-model runs the wall-time impact is the dominant cost; for hosted models (Anthropic) this is metered tokens. Mitigated by Phase 4 heuristic pre-filter when corpus data justifies the engineering.
- Adds a new optional field to `Outcome` — backwards-compatible at the JSON layer (consumers tolerating missing keys) but requires aqueen-eval loader updates.
- Risks new confabulation patterns specific to diff content (e.g. spurious "alias method detected" claims).

**Mitigations:**
- Tight tool-call schema (`{ grade: pass|concerns, notes: string }`) mirroring `Critic.cs:39-49`.
- Diff-size cap (~200 lines or ~50 files) with "diff truncated" surfaced in Notes.
- Observational-only — cannot affect mechanical floor or downstream actions in v1.

## Alternatives considered

**Option A — Enrich the existing Critic prompt with diff content.** Simplest path; one LLM call instead of two. Rejected because conflating diff inspection with trajectory review compounds the prompt complexity that already triggered the 2026-05-17 confabulation incident. The Critic.cs fix narrowed the LLM's latitude; this option would re-widen it.

**Option C — Roslyn-based static-diff analyzer (no LLM).** Deterministic, zero LLM cost. Rejected because Roslyn is a heavy dependency for narrow coverage — "incomplete refactor" is fundamentally an intent-bound judgment, not a structural property. Also locks the grading layer to .NET at v1 (the rest of AQueen is language-agnostic).

**Option D — Heuristic pre-filter + LLM-judge fallback (regex/textual heuristics, LLM only when flagged).** Lower per-run cost than the chosen option. Rejected at v1 because we don't yet know which patterns to flag — the heuristic rules need to be informed by the kinds of issues the LLM judge actually catches. Will be revisited as **Phase 4** of the recommended option once Phase 2-3 produces a corpus.

## Phased plan

### Phase 1 — `DiffSnapshot` service
- New `IDiffSnapshot` + `WorkingDirDiffSnapshot` impl that captures a textual diff of the working directory at run end against its initial state.
- Output: `runs/<runId>/diff.json` (sibling to `outcome.json`).
- Schema sketch (decided at impl time, not here): `{ files: [{ path, status: added|modified|deleted, beforeHash, afterHash, diff: string }], truncated: bool }`.
- No grader yet. The diff alone has debugging value (mirrors AB#19's body-capture motivation).
- **Verifiable end:** running any fixture writes a parseable `diff.json` with non-empty file list when `src/` was edited.

### Phase 2 — `SemanticGrader` role
- New class `AQueenApp/Engine/Repair/SemanticGrader.cs` mirroring `Critic` structure: tool-call schema, fallback parser, tight system prompt.
- Takes `(ExecutionContract, IReadOnlyList<ExecutionLedgerEntry>, DiffSnapshot)`. Returns `(SemanticGrade, Notes)` where `SemanticGrade ∈ {Pass, Concerns}`.
- Wire into the post-run pipeline AFTER Critic, BEFORE `Outcome` serialization. New optional fields on `Outcome` record: `SemanticGrade?` + `SemanticGradeNotes?`.
- Critic + mechanical floor unchanged.
- **Verifiable end:** SampleProject fixture run produces an Outcome with a non-null `SemanticGrade`; full test suite still green; aqueen-eval still parses (with the new fields ignored for now).

### Phase 3 — Eval-side surfacing
- Update `aqueen-eval/src/aqueen_eval/loader.py` + `analyzer.py` + `report.py` to parse and bucket `SemanticGrade`.
- New report section: "Semantic grade vs mechanical pass" cross-tab. e.g. "(mechanical=success, semantic=concerns) = N runs" — the suspect-pass bucket.
- **Verifiable end:** `aqueen-eval summary` shows the new section against a fresh run-set; all existing tests pass.

### Phase 4 (deferred) — Heuristic pre-filter
- Lightweight diff heuristics (regex alias-detection, file-count thresholds, sentinel keywords) emit `suspicious | clean`.
- `clean` → skip LLM, return `Pass` with note "heuristic-cleared".
- `suspicious` → run the SemanticGrader LLM call on the flagged subset.
- Build only after Phase 2-3 has produced a corpus of "what does the LLM grader actually flag?" Don't speculate-build heuristics.

## Open questions

- Should `SemanticGrade` appear in `GET /api/runs/{id}` (`RunMessage`)? Probably yes for parity with `criticVerdict`. Decide at Phase 2 impl.
- Diff-size cap before truncation: 200 lines / 50 files is a reasonable v1 guess; revisit after seeing real fixture diffs.
- Does the grader share `ModelProfileRef` with Critic (currently inherits the IdeAnt model)? Default yes; only split if telemetry shows the IdeAnt model is consistently a poor grader.
