---
status: active
app: AQueenApp
feature: AB#453 — per-run Telegram forum-topic answer routing
created: 2026-06-10
last-updated: 2026-06-10
purpose: live acceptance smoke for AB#453. The automated suites (Comms 138, AQueen 353) prove the units; this is the only check that proves the property end-to-end — that a `/answer` typed inside one run's forum topic resolves THAT run when 2+ runs are concurrently awaiting owner input.
audience: whoever deploys Comms + AQueenApp and runs the AB#453 acceptance pass
---

# AB#453 multi-run answer smoke

## 0. What this verifies

The bug (observed live before AB#453): with two runs paused on `AskOwner`, a bare `/answer` cannot be routed — the single-awaiter fallback correctly refuses to guess, so the answer is dropped. AB#453 gives each run its own Telegram **forum topic**; answering inside a topic carries `message_thread_id`, which AQueen maps back to the right run.

**This smoke passes only if:** with two runs concurrently awaiting, answering inside run A's topic completes **run A** (and answering in run B's topic completes **run B**) — proven by the **tier-1** log line, not the tier-3 fallback.

Merged state under test: Comms `origin/master` (`#22` `3d281c2` + `#23` `fdbeaae`, published `Comms 1.0.141`), AQueen `origin/main` (`#54` `1e14998`, pins `Comms 1.0.141`).

## 1. Prerequisites (manual, cannot be automated)

| # | Step | One-time? | Notes |
|---|------|-----------|-------|
| 1 | A Telegram **forum supergroup** (Topics enabled in group settings) | yes | Plain groups/channels do NOT support `message_thread_id`. Topics MUST be on. |
| 2 | A Telegram **bot** added to that group as an admin with **Manage Topics** permission | yes | Topic create/close calls Telegram `createForumTopic`/`closeForumTopic` via the bot. |
| 3 | The **owner chat id** = the supergroup's chat id (the id ChatId-auth compares against) | yes | Owner-message auth is chat-id only (`TelegramUpdateProcessor.IsFromOwner`). |
| 4 | Comms + AQueen deployed/running, reachable to each other, with a **matching API key** | per env | See §2. Comms gate is fail-closed (`Comms:ApiKey` required); AQueen must send the same key. |
| 5 | A goal that makes a run pause on **`AskOwner`** | — | **Model-dependent — no fixed goal guarantees it.** A run pauses only when the model emits the `ask_owner` tool (`IdeAnt.cs:306-308`), which it's instructed to do only when "genuinely blocked on a decision a human must make" (`IdeAnt.cs:70-72`). Use the best-effort phrasings in §3 step 2; for a *guaranteed* two-run pause use the deterministic seam in §5a. |

## 2. Config checklist (exact keys)

**Comms** (`CommsApp/appsettings*.json`):
| Key | Value |
|---|---|
| `Comms:DefaultChannel` | the channel id, e.g. `approvals` |
| `Comms:Channels:<ch>:Mode` | `LongPoll` |
| `Comms:Channels:<ch>:Settings:BotToken` | bot token (prefer env/user-secret, not committed) |
| `Comms:Channels:<ch>:Settings:ChatId` | the forum supergroup chat id (owner id) |
| `Comms:SigningKey` | correlation-token HMAC key (required) |
| `Comms:ApiKey` | the shared API key (fail-closed gate over `/api/comms/*`, header `X-Comms-Api-Key`) |
| `Comms:Store` | `Sqlite` (durable; the default) |
| `ConnectionStrings:CommsInbox` | inbox DB, default `Data Source=comms-inbox.db` (persists on the Azure Files mount) |

**AQueen** (`AQueenApp/appsettings*.json`):
| Key | Value |
|---|---|
| `InboxConsumer:Enabled` | **`true`** (off by default — the consumer won't poll otherwise) |
| `InboxConsumer:ChannelId` / `DefaultWorkingDir` | per the run target |
| `CommsClient:BaseAddress` | Comms's URL (see port note below) |
| `CommsClient:ApiKey` | **must equal** `Comms:ApiKey` (else 401 / fail-closed) |
| `CommsClient:PollWaitSeconds` / `MaxTotalWait` / `RetryBackoff` | defaults 30 / 1h / 2s |

> **Ports (canonical 5113, AB#549/AB#550):** Comms runs on `http://localhost:5113` (`run-local.ps1` default). AQueen's own launch profile still defaults to `5001`/`7001`, which would collide if you started Comms on a default profile too — so launch AQueen on a distinct port (`--urls http://localhost:5000`) and leave `CommsClient:BaseAddress` at its tracked default `http://localhost:5113`. Full bring-up: `local-hitl-loop.md`.

## 3. Smoke procedure

Run both services (deployed, or locally `dotnet run --project CommsApp` and `dotnet run --project AQueenApp` on distinct ports). Tail both logs.

1. **Confirm the consumer is polling.** AQueen log: `Comms inbox consumer started; polling from cursor '{Cursor}'.` (`CommsInboxConsumer.cs:65`). If you instead see `Comms inbox consumer disabled (InboxConsumer:Enabled=false); not polling.` → fix §2 and restart.
2. **Start run A.** In the supergroup (General topic), send a goal worded to maximize an `ask_owner` (model still decides — see §1.5). Best-effort phrasings: state a real fork with no safe default and explicitly tell it to ask, e.g.
   - `/goal Implement the cache as either in-memory or file-based — these are not equivalent; ask me which before proceeding.`
   - `/goal The requirement is ambiguous between rounding tax up vs down; ask me which to use, don't assume.`
   If the run finishes without pausing, the model chose a default — retry with a sharper fork, or use the deterministic seam (§5a).
   - Comms log: `Enqueued owner inbound Goal for run {RunId}.` (`TelegramUpdateProcessor.cs:106`).
   - AQueen log: `Started AQueen run {A} for inbox run key {RunKey}.` then `Created Telegram topic {threadIdA} for run {A}.` (`CommsInboxConsumer.cs:167,203`).
   - A new **forum topic** appears in the group; run A's question is posted **inside that topic** (`Run {A} paused awaiting a human answer; question sent to owner.` `RunInputAwaiter.cs:139`).
3. **Before answering A, start run B.** Send a second `/goal …`. Confirm a **second** topic is created (`threadIdB`) and run B's question lands in topic B.
   - Both runs are now parked. This is the exact 2-awaiting condition that broke pre-AB#453.
4. **Answer run A inside topic A.** Open topic A in Telegram, reply `/answer <A's answer>`.
5. **Answer run B inside topic B.** Reply `/answer <B's answer>` inside topic B.

## 4. Pass / fail criteria

**PASS** — all of:
- Step 2/3 created **one distinct topic per run** (two topics).
- On step 4, AQueen logs **tier 1** for run A: `Answer for run key {threadIdA} resolved run {A} via topic thread {threadIdA} (tier 1).` (`CommsInboxConsumer.cs:295`) — and run **A** (not B) proceeds/completes.
- On step 5, the same tier-1 line resolves run **B**.
- On each completion: `Reported run {RunId} completion to owner: {Status}.` (`OwnerRunCompletionNotifier.cs:68`) and the run's topic is closed (`CloseRunTopicAsync`, `:88-114`).

**FAIL** — any of:
- The tier-3 line appears for a topic answer: `…resolved the lone awaiting run via single-awaiter fallback (tier 3).` (`:314`) — routing fell back instead of using the topic (the bug).
- `Answer for run key {RunKey} matched no awaiting run …; ignoring` (`:320`) — the answer was dropped.
- The wrong run completes, or only one topic was created for two runs.

## 5. Negative control (prove the topic path is actually doing the work)

With both runs still awaiting, send a bare `/answer x` in the group **General** area (NOT inside a topic). Expected: **no** tier-1 resolve; you should see tier-3 attempt and, with 2 awaiting, the **ignore** warning (`:320`) — i.e. the old ambiguity. This confirms the green result in §4 came from topic correlation, not luck.

## 5a. Determinism — why the live smoke can't be fully scripted, and what to rely on

`AskOwner` is **inherently model-dependent**: a run pauses only if the model emits the `ask_owner` tool (`IdeAnt.cs:306-308`), which it's told to use only when genuinely blocked (`IdeAnt.cs:70-72`). There is **no goal string that guarantees a pause** — §3 step 2 only raises the odds. So split the proof:

- **The routing logic (the actual AB#453 fix) is proven deterministically by tests, not the live smoke.** The keystone unit test `HandleAnswer_TwoAwaitingRuns_TopicThreadRoutesToCorrectRun` (`AQueenAppTest/BackgroundTasks/CommsInboxConsumerTests.cs`) parks two awaiting runs and asserts a thread-id answer resolves the correct one via tier 1, never tier 3. That's the guarantee; the live smoke does not need to re-prove it.
- **For a guaranteed end-to-end two-run pause without depending on the model:** `IdeAnt` takes an injectable `IRunInputAwaiter` + a scriptable `IModelGateway` (constructor at `IdeAnt.cs:138`; doubles at `AQueenAppTest/Engine/IdeAntAskOwnerTests.cs:286-306`). A scripted gateway that emits `ask_owner` + a blocking awaiter parks a run on demand — drive two and resolve each. Use this if you need a repeatable harness; it's the deterministic complement to AB#502's lifecycle work.
- **What the LIVE smoke uniquely proves (and tests can't):** the real Telegram round-trip — that the bot actually creates a forum topic per run, threads the question into it, and that an owner reply *inside* that topic carries `message_thread_id` back through Comms to tier-1. That plumbing is the only thing requiring a human + a real bot; everything else is covered by tests.

So: run §3 best-effort to exercise the real Telegram path at least once; lean on the keystone test for the routing guarantee.

## 6. Troubleshooting

**6.1 First threaded `/answer` errors / routing silently dead, log shows a SQLite error.**
Cause: pre-existing inbox DB missing the `MessageThreadId` column (`EnsureCreated` never alters an existing table). The AB#453 fix (`InboxSchemaUpgrade`, `Program.cs` `IsSqlite()` block) backfills it on startup. Verify the column exists:
```sql
-- against the Comms inbox DB (default comms-inbox.db)
SELECT name FROM pragma_table_info('InboxMessages') WHERE name = 'MessageThreadId';
```
Expect one row. If absent, the backfill didn't run — confirm Comms started with `Store=Sqlite` and check startup logs.

**6.2 AQueen never starts a run / no topics.** `InboxConsumer:Enabled` is false, or `CommsClient:BaseAddress` is wrong, or the API key mismatches (Comms gate is fail-closed → 401). Check AQueen poll logs and Comms request logs.

**6.3 No topic is created; questions go to the group root; answers fall to tier 3.** `Created Telegram topic …` is absent and you see `Topic creation threw for run {RunId}; continuing without a topic.` (`CommsInboxConsumer.cs:219`) or the `result.IsFailure` warning (`:207`). Cause: the chat isn't a forum supergroup, or the bot lacks **Manage Topics**. Fix §1.1–1.2. (By design a topic-create failure degrades to the single-awaiter fallback — correct for one run, but it re-exposes the multi-run ambiguity, so it must not fail in a real deploy.)

**6.4 Both services fight over a port.** See the §2 port-clash note; assign distinct ports.

**6.5 Owner messages rejected.** Comms log `Rejected Telegram message from non-owner chat {ChatId}.` (`TelegramUpdateProcessor.cs:80`) — the configured owner `ChatId` ≠ the supergroup id. Fix §2.

## 7. Reference

| Item | Value / location |
|---|---|
| Comms run | `dotnet run --project CommsApp` |
| AQueen run | `dotnet run --project AQueenApp` |
| Comms topic endpoints | `POST /api/comms/topics` (create), `POST /api/comms/topics/{messageThreadId}/close` |
| Comms inbox poll | `GET /api/comms/inbox?after={cursor}&wait={s}` (API-key gated) |
| API-key header | `X-Comms-Api-Key` |
| Topic-create log | `Created Telegram topic {ThreadId} for run {RunId}.` — `CommsInboxConsumer.cs:203` |
| Tier-1 (PASS) log | `Answer for run key {RunKey} resolved run {MappedRunId} via topic thread {ThreadId} (tier 1).` — `:295` |
| Tier-3 / ignore (FAIL) logs | `:314` / `:320` |
| Question-threaded log | `Run {RunId} paused awaiting a human answer; question sent to owner.` — `RunInputAwaiter.cs:139` |
| Completion + topic close | `OwnerRunCompletionNotifier.cs:68,88-114` |
| Column check | `pragma_table_info('InboxMessages')` |

## 8. Teardown

Stop both services. The per-run topics auto-close on run completion; manually delete any topics left by failed/abandoned runs. The in-memory `RunTopicMap` clears on AQueen restart (no persisted state to clean).

## Gaps flagged (per runbook audit)

- **`AskOwner` determinism (resolved, not eliminated):** investigated — a pause is inherently model-dependent (`IdeAnt.cs:306-308`); no goal guarantees it. §3 gives best-effort phrasings, §5a splits the proof (routing → keystone test; real-Telegram plumbing → live smoke; guaranteed pause → injectable-awaiter seam). The residual is intrinsic to a model-driven loop, not a doc gap.
- Sections 7/9/10/11 of the canonical 12-section template (cost, glossary, where-to-ask) are omitted as N/A for an acceptance smoke.
