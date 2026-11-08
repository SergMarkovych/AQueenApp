# Runtime Security — Model Gateway and Action Sandbox

> Where secrets live. What a model call looks like. How an Execution Ant is prevented from doing things its ExecutionContract did not authorize.

Sources:
- [docs/03-runtime-adaptive-execution.md](03-runtime-adaptive-execution.md) §15 (Safety Rules)
- [docs/03-execution-truth.md](03-execution-truth.md) §3.5–3.6 (allowed/forbidden actions)
- [docs/adr/0002-claude-only-via-anthropic-sdk.md](adr/0002-claude-only-via-anthropic-sdk.md)

Status: **draft**, Phase 1.

---

## 1. Purpose

The Runtime Adaptive Execution Layer spec (§15) sets seven safety rules: no contract-less execution, no out-of-bounds actions, no unauthorized escalation, no hidden actions, no direct secret access, no direct model access, no contract self-mutation. This document defines the two enforcement boundaries that make those rules real at v1:

1. **Model Gateway** — the single mandatory hop for every LLM call. Owns secrets, audit, retry, and SDK translation.
2. **Action Sandbox** — the runtime check inside each Execution Ant that refuses anything the ExecutionContract does not allow.

If a future capability is not bounded by one of these two boundaries, it is unsafe by definition and needs its own ADR.

## 2. Scope

| In scope at v1 | Out of scope at v1 (Phase 5+) |
|---|---|
| Single-provider Model Gateway (Claude via Anthropic .NET SDK) | Multi-provider routing |
| Env-var secret loading with broker interface for later | OS keychain, DPAPI, Azure Key Vault, HSM |
| In-process action sandbox per Ant | Network-level egress policy |
| Per-call retry on transient errors | Per-run rate limiting |
| JSONL audit log alongside ledger | Audit log signing, encryption at rest |
| One-tenant local execution | Multi-tenant isolation |

## 3. Model Gateway — surface

The Gateway is a single component, `AQueen.Host.ModelGateway`, with one public method:

```csharp
public interface IModelGateway
{
    Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct);
}
```

Rules:

- **Every** model call in AQueen routes through `IModelGateway.CallAsync`. No other component references the Anthropic SDK directly. A grep for `Anthropic.` outside `AQueen.Host/ModelGateway/` is a CI failure (Phase 2 wires this as a Roslyn analyzer or a simple test).
- The Gateway is injected as `IModelGateway` everywhere it's used (Queen, Planner, IdeAnt, Critic, Healer). Replacing it in tests is a one-line registration.
- The Gateway owns the SDK client and the API key. Callers pass typed AQueen records and receive typed AQueen records — they never see the SDK surface.

## 4. ModelRequest / ModelResponse — schemas

### 4.1 ModelRequest

```
ModelRequest {
  // Linkage (mandatory for audit)
  runId            : Ulid
  contractId       : Ulid
  taskId           : Ulid
  stepNumber       : int             // 0 for pre-run calls (Planner), 1+ for in-loop
  callerActorId    : string          // "queen" | "planner" | "ide-ant" | "critic" | "healer"

  // Model selection
  modelProfileRef  : string          // resolves to a concrete Claude model id

  // Prompt
  systemPrompt     : SystemPromptPart[]   // ordered; supports cache directives
  messages         : Message[]
  tools            : ToolDefinition[]     // empty when no tool-use needed

  // Bounds
  maxOutputTokens  : int
  temperature      : decimal?             // null = SDK default
  stopSequences    : string[]             // optional

  // Caching directives
  cacheStrategy    : CacheStrategy        // see §6
}

SystemPromptPart {
  text         : string
  cacheControl : CacheControl?            // { type: "ephemeral" } enables prompt caching for this part
}

Message {
  role     : "user" | "assistant"
  content  : ContentBlock[]
}

ContentBlock (discriminated union):
  | { kind: "text",       text: string,                     cacheControl?: CacheControl }
  | { kind: "tool_use",   toolCallId: string, name: string, input: object }     // assistant role only
  | { kind: "tool_result", toolCallId: string, output: object, isError: bool }  // user role only

ToolDefinition {
  name         : string                   // matches ActionDescriptor.kind
  description  : string
  inputSchema  : object                   // matches ActionDescriptor.schema
  cacheControl : CacheControl?
}

CacheControl { type: "ephemeral" }
```

### 4.2 ModelResponse

```
ModelResponse {
  callId            : Ulid               // assigned by Gateway, surfaces in audit log
  modelId           : string             // concrete model id used (post-resolution of modelProfileRef)
  content           : ContentBlock[]     // assistant blocks; can mix text and tool_use
  stopReason        : "end_turn" | "tool_use" | "max_tokens" | "stop_sequence" | "model_error"
  usage             : ModelUsage         // same type as in execution-truth.md §4.1
  attempt           : int                // 1-indexed; >1 if retries occurred
  durationMs        : int                // wall clock for the final successful attempt
  totalDurationMs   : int                // wall clock including retries
}
```

`ModelUsage` is defined in [docs/03-execution-truth.md §4.1](03-execution-truth.md#41-inner-records). Cache-read and cache-creation tokens come from the Anthropic response and are stored as-is.

## 5. Anthropic SDK translation rules

The Gateway maps AQueen types to/from whichever Anthropic .NET SDK is current at .NET 10 (final package choice locked in Phase 2; see ADR-0002).

| AQueen | Anthropic SDK |
|---|---|
| `ModelRequest.systemPrompt` (ordered parts with `cacheControl`) | `system` parameter as array of content blocks with `cache_control: { type: "ephemeral" }` on marked parts |
| `ModelRequest.messages[].content[]` | `messages[].content[]` blocks of type `text`, `tool_use`, `tool_result` |
| `ModelRequest.tools` | `tools` parameter, each entry an object with `name`, `description`, `input_schema`, `cache_control` |
| `ModelRequest.maxOutputTokens` | `max_tokens` |
| `ModelRequest.temperature` | `temperature` (omit when null) |
| `ModelRequest.modelProfileRef` | resolved to model id, passed as `model` |
| Anthropic response `content` blocks | `ModelResponse.content` of matching kind |
| Anthropic response `stop_reason` | `ModelResponse.stopReason` (string mapped to enum) |
| Anthropic response `usage` | `ModelResponse.usage` (input/output/cache-read/cache-creation tokens) |

Cost in `ModelUsage.cost` is computed by the Gateway from `usage` × the per-model pricing table held in the Gateway's resource file. Pricing changes are PRs against that file.

## 6. Prompt caching strategy at v1

Anthropic prompt caching reduces cost on long, stable prefixes. v1 strategy:

- **Cache**: the system prompt (role description + ExecutionContract excerpt + tool definitions). Long and stable per run.
- **Cache**: the `tools` array. Stable per run.
- **Do not cache**: per-step observations and tool results. They change every step.

`CacheStrategy` enum (v1):

```
enum CacheStrategy {
  None,                    // no cache_control anywhere; for dev / debug
  CacheSystemAndTools      // default for in-loop calls
}
```

Cache hit ratio is recorded per call in the audit log (`cacheReadTokens / inputTokens`). Phase 4 will tune the strategy based on observed numbers.

## 7. Secret handling

### 7.1 At v1

- Single secret: the Anthropic API key.
- Source: environment variable `ANTHROPIC_API_KEY`.
- Loaded at Gateway construction. Once loaded, the key is **never logged, never serialized, never accessible to any other component**.
- A missing/empty key at startup fails the Host immediately with a clear error message. No fallback path; no key means no run.

### 7.2 The broker interface

Even at v1 the key flows through an interface so the upgrade is trivial:

```csharp
public interface ISecretProvider
{
    Task<string> GetSecretAsync(string name, CancellationToken ct);
}
```

The registered implementation is `HostSecretProvider` (ADR-0024 D3). Host-only secrets (today the ledger HMAC key, `AQUEEN_LEDGER_HMAC_KEY`) resolve from `IHostSecretStore` first: `DpapiHostSecretStore`, one DPAPI CurrentUser blob per secret under `%LOCALAPPDATA%\AQueen\secrets`, with the directory and file ACL'd to the host user only and inheritance cut; the secret name is the DPAPI entropy. The `EnvVarSecretProvider` fallback stays for tests and CI and is refused for host-only secrets when `GovernanceLanes:RunCodeIsolationAttested=true`. `LedgerKeySourceStartupGuard` fails startup in that mode when the key is in the host's environment, persisted in the User or Machine scope, or missing from the store, and otherwise warns while the key comes from the environment. Every other secret (the model API key) still comes from the environment. The owner moves the key with `scripts/migrate-ledger-key.ps1` (`AQueenApp ledger-key migrate`): store, re-verify every chained ledger with the stored key, then delete the HKCU variable. Same-user code can still decrypt the store; ADR-0024 Phase 3 closes that. Still to come:

- `KeychainSecretProvider` (macOS)
- `LibSecretProvider` (Linux)
- `AzureKeyVaultSecretProvider` (cloud, ADR-0024 D3: fetched at runtime with the managed identity, deferred until App Service is a target)

Only the Gateway and the ledger signer (AB#754) resolve `ISecretProvider`.

### 7.3 Disallowed at any phase

- Secrets in `ExecutionContract` fields. The contract is logged to disk.
- Secrets in `ModelRequest` or `ModelResponse`. They cross the Gateway boundary and are audited.
- Secrets in environment variables of child processes spawned by `run_tests`. The Gateway-loaded key is not propagated to subprocesses.
- Secrets in ledger entries or outcomes.

## 8. Audit log

Every Gateway call writes one row to `runs/<runId>/model-calls.jsonl`:

```
ModelCallAuditRow {
  callId               : Ulid
  runId                : Ulid
  contractId           : Ulid
  taskId               : Ulid
  stepNumber           : int
  callerActorId        : string
  modelId              : string
  attempt              : int
  startedAt            : Instant
  finishedAt           : Instant
  durationMs           : int
  inputTokens          : int
  outputTokens         : int
  cacheReadTokens      : int
  cacheCreationTokens  : int
  cost                 : Money
  stopReason           : string
  outcome              : "success" | "retried" | "failed"
  errorClass           : string?         // present iff outcome != success
  requestHash          : string          // sha256 of canonical request JSON, hex
  responseHash         : string?         // sha256 of canonical response JSON; absent on failure
  provider             : string?         // AB#822: serving gateway — "anthropic" | "claude-cli" | "ollama" | "llamacpp"; absent on pre-AB#822 rows
  host                 : string?         // AB#822: serving endpoint host[:port] only (never userinfo/path/query); absent for claude-cli
}
```

- The audit row **never contains the request or response bodies**. Bodies can leak secrets, prompts, or fixture contents to anyone with disk access.
- Full request/response bodies are written to `runs/<runId>/artifacts/model-calls/<callId>.json` **only when** `AQUEEN_GATEWAY_FULL_AUDIT=1` is set. Default off. This is for debugging, not normal operation.
- The audit log is append-only with the same partial-line discipline as the ledger ([03-execution-truth.md §5.1](03-execution-truth.md#51-jsonl-discipline)).
- Total cost and total token usage in `outcome.json` are computed by summing this file at run end.

## 9. Retry policy

```
RetryPolicy {
  maxAttempts        : 3
  backoffMs          : [1000, 2000, 4000]    // before attempts 2, 3, 4
  jitterPct          : 25                    // ±25% applied to each backoff
  transientStatuses  : [429, 500, 502, 503, 504]
  transientNetwork   : [TimeoutException, HttpRequestException-with-no-status]
  nonTransient       : everything else, including 400/401/403/404 and ModelErrorContent
}
```

Each attempt produces its own `ModelCallAuditRow` with the appropriate `attempt` number. `ModelResponse.attempt` is the number of the final successful attempt (or absent on terminal failure). The Gateway is the only place retries happen — callers must never wrap `CallAsync` in their own retry loop.

A retry-budget-exhausted failure surfaces as `stopReason = "model_error"` and triggers `StopCondition.modelError` in the Ant's runtime loop (see [03-execution-truth.md §6](03-execution-truth.md#6-failurehandling)).

## 10. Action Sandbox

The Gateway protects the model surface. The **Action Sandbox** protects everything else an Ant can do.

### 10.1 Boundary

Every action an Execution Ant takes goes through a single dispatcher:

```csharp
public interface IActionDispatcher
{
    Task<ActionResult> DispatchAsync(Action action, ExecutionContract contract, CancellationToken ct);
}
```

The dispatcher performs the following checks **in order** before invoking any handler:

1. **Allowed-action gate.** `action.kind` MUST appear in `contract.allowedActions`. Otherwise: `ContractViolationException("action.kind not allowed")`.
2. **Input schema validation.** `action.input` MUST validate against the matching `ActionDescriptor.schema`. Otherwise: `ContractViolationException("input does not match schema")`.
3. **Bound enforcement.** Every `BoundSpec` on the descriptor MUST be satisfied. For v1:
   - `pathGlob`: the resolved path MUST stay inside `contract.environment.workingDir` after normalization, MUST NOT contain `..` segments, MUST match the glob pattern.
   - `command`: the command string MUST equal the bound exactly (no flags injected, no shell expansion).
   - Protected paths (AB#818): a write-class action MUST NOT target the working dir's `aqueen-fixture.json` (case-insensitive; 8.3 aliases, trailing dots/spaces, `:stream` suffixes and junctions back to the working dir included), or any path with a `.git` segment at any depth (the directory, anything under it, or a `.git` gitdir file; also checked on the real parent path, AB#850), or a build or test configuration file at any depth (AB#861: `*.props`, `*.targets`, `*.sln`, `*.slnx`, `*.slnf`, `*.runsettings`, `*.user`, `global.json`, `nuget.config`, `Directory.Build.rsp`; AB#895: `testconfig.json`, `*.testconfig.json` and `Properties/launchSettings.json`, which `dotnet test` on the testing platform applies to the test app; matched on the last path segment (and the folder before it for `launchSettings.json`), case-insensitive, with the stream suffix and trailing dots/spaces cut), whatever the path glob allows. `create_file` is also refused a new project file (any extension ending in `proj`, e.g. `*.csproj`; AB#867). Existing project files stay editable, because a real fix may add a `PackageReference`; `ProjectShapes` and the `requireBaselineTests` check guard what such an edit may change (see [03-execution-truth §3.2](03-execution-truth.md#32-successcriterion-and-checkspec)). Otherwise: `ContractViolationException("protected-path")`.
4. **Forbidden-action gate.** No `ForbiddenAction` pattern in `contract.forbiddenActions` may match. Otherwise: `ContractViolationException("matches forbidden pattern <rule>")`.

Only then is the handler invoked. The handler itself MUST NOT re-derive permission; it trusts the dispatcher.

### 10.2 Handler bounds at v1

- `read_file`: opens with `FileShare.Read`, never `FileShare.ReadWrite`. Reads bounded by `contract.environment.workingDir`.
- `edit_file`: requires `oldContent` to match current file content exactly before writing (atomic compare-and-swap via temp file + rename). Prevents drift if the Ant's mental model lags reality.
- `create_file` (AB#867): input `{ path, content }`; writes the content exactly (UTF-8, 1 MiB cap) to a path that does not yet exist as a file or directory in any letter case, creating missing parent directories inside the working dir. Containment is checked again after the directories exist; the write goes to a temp file in the target directory, renamed into place without overwrite. It passes the same dispatcher gates as the edit tools, and the protected-path gate also refuses a new project file. Rollback deletes the created file (its before-image is "did not exist") and removes the directories created for it while they are empty.
- `run_tests`: spawns the exact command from `BoundSpec.command`, with `cwd = contract.environment.workingDir`, `UseShellExecute = false`, only allowlisted host variables inherited (`ChildEnvironment`, AB#818 / AB#831; the same scrub applies to the reference-tests child and host git, since the first two run the repo's own build and test code). Allowed: OS basics (`PATH`, `PATHEXT`, `SystemRoot`, `SystemDrive`, `windir`, `ComSpec`, `TEMP`, `TMP`, `TMPDIR`, `USERPROFILE`, `HOME`, `HOMEDRIVE`, `HOMEPATH`, `USERNAME`, `USERDOMAIN`, `COMPUTERNAME`, `OS`, `APPDATA`, `LOCALAPPDATA`, `ProgramData`, `ALLUSERSPROFILE`, `PUBLIC`, `DriverData`, `PSModulePath`, `PSModuleAnalysisCachePath` (the hosted CI image points it at a pre-warmed module cache; without it Windows PowerShell's first command rescans every module), the `ProgramFiles` / `CommonProgramFiles` family, `NUMBER_OF_PROCESSORS`, `PROCESSOR_*`), locale (`LANG`, `LC_*`) and the prefixes `DOTNET_`, `ASPNETCORE_` (but not a configuration section such as `DOTNET_ConnectionStrings__Redis`: `__` or `:` after the prefix), `NUGET_`, `VSS_NUGET_`, `NuGetPackageSourceCredentials_`; any other name, secret-shaped or not, is dropped. An allowed name is still dropped when it matches the secret rules: `ANTHROPIC_*`, `AQUEEN_LEDGER_HMAC_KEY`, the managed / workload identity variables (`IDENTITY_ENDPOINT`, `IDENTITY_HEADER`, `IDENTITY_SERVER_THUMBPRINT`, `IMDS_ENDPOINT`, `MSI_ENDPOINT`, `MSI_SECRET`, `AZURE_FEDERATED_TOKEN_FILE`, `AZURE_CLIENT_CERTIFICATE_PATH` / `_PASSWORD`; AB#850, also stripped from the Claude CLI child), names starting `CommsClient__` / `Comms__` / `Telegram__` (or the `:` form), any name containing `ApiKey`, `BotToken`, `HmacKey`, `Secret`, `Password`, `Passwd`, `Credential` or `Token` (case-insensitive, `_` and `:` ignored, so `COMMS_API_KEY` counts), and any name ending in `_PAT` (`*_PATH` is unaffected); every rule is also checked after a `DOTNET_` / `ASPNETCORE_` configuration prefix. Deliberately kept, checked before every rule: `NUGET_*`, `VSS_NUGET_*` and `NuGetPackageSourceCredentials_*` (the private-feed credential restore needs), so these credentials DO reach repo code. stdout, stderr, exit code captured into `ActionResult.output`.
- Host-side git (AB#850): the host runs git itself only through `HostGit` (today: the working-tree probe's read-only `status` behind `GET /api/projects/{id}/working-tree`, which the New task dialog uses for its uncommitted-changes notice before a safe task start, AB#857; and Ship's Keep / Discard, ADR-0025, which reads refs and `status`, then runs `switch -c`, `add`, `commit --only`, `restore --staged`, `switch` and `branch -D` on the local repo only). The resume fingerprint runs no git (AB#851): it walks the working dir and hashes the git dir's files that shape this worktree (HEAD, the ref it names, packed-refs, reftable, index, config, info, hooks) as raw bytes, failing closed on a link in the git dir, an unreadable file or a symref in HEAD's branch. It refuses when the repo config's `core.hooksPath`, `include.path`, `includeIf.*.path`, `core.attributesFile` or `core.excludesFile` resolves outside what it hashes, or the config does not parse or holds a NUL (an included file in the hashed set is checked the same way, and an include inside it refuses); the owner is told which pointer or link refused (AB#879). bin/ and obj/ are deleted on resume, after the fingerprint matches and before the run builds; a delete that fails refuses the resume. The fingerprint and the delete run again when the executor picks the resumed run up, right before it claims it (the run may have waited behind another run, or across a restart); a mismatch or a failed delete puts it back to Paused (AB#887). This catches tree changes made and finished while the run waited, before the claim; it does not stop an escaped process still alive that writes after the check and before the first build (for example one woken by the purge's own deletes), which only ADR-0024 Phase 3 closes. Residual: the claim clears the stored pause, so a host shutdown right after it leaves an Interrupted run that the startup scan re-drives with no tree check. `node_modules/` and command-running config keys stay residuals (AB#887). Each call carries command-scope overrides that beat the agent-writable repo config (`core.fsmonitor=false`, `core.hooksPath` = null device, `core.untrackedCache=false`, `diff.external=`, `core.pager=cat`, `protocol.file.allow=never`, `safe.bareRepository=explicit`, `commit.gpgSign=false`, `log.showSignature=false`, empty `gpg.program` / `gpg.ssh.program` / `gpg.x509.program`, `gc.auto=0`, `maintenance.auto=false`, `submodule.recurse=false`, `--no-optional-locks`), runs with no system or global config and no inherited `GIT_*` variables, and empties every filter driver the repo config names, because `git status` runs the clean filter on stat-dirty files. Status runs with `--ignore-submodules=dirty`, so no child git statuses a submodule with its own drivers. Ship reads back only `core.autocrlf` / `core.eol` / `core.safecrlf` / `user.name` / `user.email` from the system and global config files (that one file each, includes off, values allowlisted), so commits keep the owner's line endings and identity; the repo's own setting for a key still wins, as it would for the owner's git. Ship sets `GIT_LITERAL_PATHSPECS=1`, names every file it adds or commits (never a whole-tree add), never forces a checkout, never merges, and runs no network command: it never pushes, fetches or opens a PR. Residual: a config rewritten between reading the driver names and the call.

### 10.3 ContractViolationException flow

When the dispatcher throws `ContractViolationException`:

1. The Ant **does not** retry the action.
2. The Ant writes one final `ExecutionLedgerEntry` whose `actualResult.status = "error"` and whose `actualResult.output["failureHandling"]` contains a `FailureHandling` record with `stopCondition = "contractViolated"` and `escalationTarget = "queen"`.
3. The run ends. Outcome is `failure`.
4. The Critic is still invoked over the ledger; its verdict appears in the outcome.

Contract violations never escalate to a human silently — the entire failure surface is in the ledger and outcome, both visible.

Exception (AB#883, ADR-0025 D2): on an "Add a feature" run with `FeatureTasks:Enabled` on, the five feature-test rules (`frozen-test`, `frozen-build-config`, `test-hook`, `non-csharp-source`, and `source-map`: a `#line` / `#pragma checksum` directive added to a C# file or, AB#895, a `.razor` / `.cshtml` source) do not end the run. The refused write is journaled as an error action result, handed back to the agent, and recorded with `verificationResult.details = "refused: <rule>"`. The fourth such refusal ends the run as above, with rule `repeated-refusals`. Since AB#894, `test-hook` does not refuse a write to a C# file outside the test roots that had test hooks by syntax at run start when the write adds none to it; the run's assembly check decides that edit at grading and fails closed when it cannot run (ADR-0025 D2, D8).

## 11. v1 worked example — one Gateway call

The IDE Ant on step 2 of the fixture run wants Claude to decide what to do next, given the current observation and tool surface. The Ant builds a `ModelRequest`:

```json
{
  "runId":         "01HV0M5W2K7Z3PXY7ZB9R0N001",
  "contractId":    "01HV0M5W2K7Z3PXY7ZB9C0NTR1",
  "taskId":        "01HV0M5W2K7Z3PXY7ZB9TASK01",
  "stepNumber":    2,
  "callerActorId": "ide-ant",
  "modelProfileRef": "claude-sonnet-4-6",
  "systemPrompt": [
    { "text": "You are the IDE Execution Ant for AQueen. ...",        "cacheControl": { "type": "ephemeral" } },
    { "text": "Contract goal: Make all tests in ... pass without ...","cacheControl": { "type": "ephemeral" } }
  ],
  "messages": [
    { "role": "user", "content": [
      { "kind": "text", "text": "Observation:\n  lastTestExitCode: 1\n  lastTestOutput: 'Assert.Equal() failure: expected 5, got -1'\n  modifiedFiles: []\nDecide the next action." }
    ]}
  ],
  "tools": [
    { "name": "read_file", "description": "...", "inputSchema": { ... }, "cacheControl": { "type": "ephemeral" } },
    { "name": "edit_file", "description": "...", "inputSchema": { ... }, "cacheControl": { "type": "ephemeral" } },
    { "name": "run_tests","description": "...", "inputSchema": { ... }, "cacheControl": { "type": "ephemeral" } }
  ],
  "maxOutputTokens": 1024,
  "temperature": 0.2,
  "stopSequences": [],
  "cacheStrategy": "CacheSystemAndTools"
}
```

The Gateway:
1. Hashes the canonical request JSON → `requestHash` for audit.
2. Resolves `claude-sonnet-4-6` to a concrete Anthropic model id via the pricing table.
3. Calls the Anthropic SDK with the translated payload.
4. On success, builds `ModelResponse`, hashes it for audit, returns to caller.
5. Writes one `ModelCallAuditRow` to `runs/<runId>/model-calls.jsonl`.

The response likely contains one `tool_use` block for `edit_file`. The IDE Ant takes that block, constructs an `Action`, and hands it to `IActionDispatcher.DispatchAsync` (Action Sandbox, §10). The dispatcher validates, runs the edit, returns an `ActionResult`. The Ant records the full step in the ledger as shown in [03-execution-truth.md §8](03-execution-truth.md#8-v1-concrete-example--fixture-run).

## 12. Threat model at v1

The v1 deployment is single-machine, single-user, local. The threats this spec defends against:

| Threat | Defense |
|---|---|
| LLM-controlled action that violates the contract (prompt injection through fixture contents, observation noise, or tool results) | Action Sandbox refuses any tool call outside `allowedActions` or violating `BoundSpec`. The model can ask; the dispatcher decides. |
| Secret leakage through ledger or outcome | Audit log stores hashes, not bodies. Full bodies behind an opt-in flag. API key never enters `ModelRequest`/`ModelResponse`. |
| Runaway costs from infinite loops or model errors | `maxSteps`, `timeout`, `tokenBudget`, `costBudget` enforced by the runtime loop. Each Gateway call increments running totals. |
| Path traversal escaping the fixture | Path normalization + `..` rejection + workingDir containment in `edit_file` / `read_file` handlers. |
| Command injection via `run_tests` | Exact-match `BoundSpec.command`; no shell; no argument concatenation. |
| A child process that outlives its command (a detached grandchild, a build server, a hung test run) | AB#845 / ADR-0024 Phase 1: every spawn goes through one launcher (`IProcessLauncher`), and a test fails on any other spawn site. Each command is created suspended, assigned to its own kill-on-close job object (no breakaway), then resumed; the job is terminated on normal exit, timeout, cancellation and host stop, and closes with the host on a crash, so the whole tree dies. `run_tests`, verify runs and reference tests are bounded by `ContractBudgets:CriterionRunTimeoutMinutes` (a `run_tests` hit reports `exitCode -1` and `timedOut`). MSBuild node reuse, the MSBuild server and the shared compiler are off for every child. Linux falls back to a new session plus a process-group kill (weaker). Same-user code can still start a process outside the job through the Task Scheduler, WMI or COM (Phase 3). |
| Accidental inheritance / echo of host secrets into child output (e.g. test stdout returned to the model) | Child process environment is an allowlist with secret rules on top (§10.2); `ANTHROPIC_*`, the ledger HMAC key, Comms/Telegram credentials and `*_PAT` tokens are not inherited. This does not stop deliberate theft by same-user code (see below). |

**Not** defended against at v1 (out of scope per §2):

- A malicious user with disk access to `runs/`.
- A compromised Anthropic SDK package.
- Deliberate secret theft by repo code (`dotnet test` runs the repo's MSBuild targets and tests as the host's OS user): it can read User-scope environment variables (`HKCU\Environment`) and on-disk settings files regardless of the child-environment scrub, and it receives the kept NuGet feed credentials. Only running repo code as a separate low-privilege user or in an OS sandbox closes this; tracked as AB#834.
- A model that crafts a tool call which is *technically allowed* but harmful (e.g., a syntactically-legal `edit_file` that breaks code). This is the Critic's job to flag, not the Sandbox's.

## 13. Mapping to C# (Phase 2 preview)

| Type / interface | Project / namespace |
|---|---|
| `ModelRequest`, `ModelResponse`, `ToolDefinition`, `ContentBlock`, `CacheStrategy`, `ModelCallAuditRow` | `AQueen.Core.Gateway` |
| `IModelGateway`, `AnthropicModelGateway`, `ISecretProvider`, `EnvVarSecretProvider` | `AQueen.Host.ModelGateway` |
| `IActionDispatcher`, `ActionDispatcher`, `ContractViolationException` | `AQueen.Host.Runtime` |
| Action handlers (`list_files`, `read_file`, `edit_file`, `replace_in_file`, `create_file`, `run_tests`; `ask_owner` is handled by the IDE Ant itself) | `AQueen.Host.Ants.Ide` |

A Roslyn analyzer or a unit test enforces: zero references to `Anthropic.*` outside `AQueen.Host.ModelGateway`.

## 14. What this document does NOT cover

- Critic's review heuristics — [docs/02-critic.md](02-critic.md), Phase 4.
- Healer's failure-analysis heuristics — covered with Critic.
- Persistent identity of an Ant across runs (capability registry, lineage) — [docs/01-identity-layer.md](01-identity-layer.md), Phase 4.
- Memory / knowledge storage — [docs/01-knowledge-layer.md](01-knowledge-layer.md), Phase 4.
- Network-level egress restrictions, OS-level sandboxing (containerization, seccomp) — Phase 5+.

## 15. Change discipline

- Adding a new `ActionKind` requires updating `allowedActions` schema and bound enforcement rules **before** any Ant uses it.
- Adding a new provider to the Gateway requires (a) ADR superseding 0002, (b) new `ISecretProvider` if credentials shape differs, (c) extension of `ModelUsage` if metrics shape differs.
- Loosening any sandbox bound (e.g., allowing `edit_file` under `tests/**`) requires explicit override at the contract level — never at the dispatcher level.
- Logging full request/response bodies in production runs requires (a) explicit `AQUEEN_GATEWAY_FULL_AUDIT=1`, (b) a documented purpose, (c) a cleanup plan.
