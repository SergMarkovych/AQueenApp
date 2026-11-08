# ADR 0021 — Durable Telegram run binding, idempotent inbox replay, resumable AwaitingInput pause

- Status: **Accepted** (2026-10-20)
- Date: 2026-10-20
- Deciders: Serg
- Tracking: AB#807 (follow-up from the AB#805/AB#806 survey, PR #170)
- Builds on: [ADR-0006](0006-hybrid-persistence.md) (EF index + JSONL ledgers),
  [ADR-0014](0014-ratify-hand-rolled-durable-substrate.md) (hand-rolled durable substrate)

## Context

Telegram-driven runs depend on correlation state that lives only in process
memory, so a host restart breaks them:

- **The Telegram-started run set**, `CommsInboxConsumer._runs`
  (`AQueenApp/BackgroundTasks/CommsInboxConsumer.cs:55`). It is keyed by the
  /goal-time correlation id that Comms mints (`TelegramUpdateProcessor.cs:93-95`
  in Comms). The consumer's own comment says no later control carries that key
  (`CommsInboxConsumer.cs:259-261`), so the map does no routing. Its only real
  job is the `IsGoalStarted` validity check (`:301-302`).
- **The owner-bound set**, `OwnerRunCompletionNotifier._ownerRuns`
  (`OwnerRunCompletionNotifier.cs:34`). It decides whether a completion notice
  goes out at all (`:55`), and it is the "active runs" list for `/control` and
  progress pings (`CommsInboxConsumer.cs:226`). After a restart it is empty, so a
  resumed run finishes without telling anyone, and `/control` sees no active
  runs.
- **The topic map**, `RunTopicMap` (`RunTopicMap.cs:17-18`), which maps a run to
  `(channel, thread)` in both directions. After a restart, a control or answer
  sent inside a topic resolves to no run (`CommsInboxConsumer.cs:232-239`).
- **The channel map**, `RunChannelMap`. This one is already half durable: the run
  row persists `ChannelId` (AB#744), and `RunResumptionService` rebinds it, but
  only for runs it re-enqueues (`RunResumptionService.cs:90`, `:110-128`). Two
  gaps remain. A blank inbound channel is bound as the configured default but
  persisted as null (`RunChannelBinder.cs:42-43`). An HTTP run without a channel
  is also null. So `Run.ChannelId` cannot tell "bound to the default channel"
  apart from "not bound".

A graceful shutdown makes this worse. Cancelling a run on host shutdown runs the
normal completion cleanup (`RunExecutionService.cs:169-205`). That cleanup sends
"finished: Interrupted", closes the topic, and drops both maps
(`OwnerRunCompletionNotifier.cs:126-132`), all for a run that
`RunResumptionService` will resume a few seconds later.

**The AwaitingInputTimedOut pause is not resumable today.** `IdeAnt` treats it as
a resumable safe-pause (`IdeAnt.cs:305-306`) and records no answer in the journal
when it times out (`IdeAnt.cs:766-772`). But the run still returns
`Stop(AwaitingInputTimedOut, OutcomeResult.Stopped)` (`IdeAnt.cs:790`), and the
Queen then writes `outcome.json` for it (`Queen.cs:294`). After that:

- the index records it as `Stopped` (`EfRunIndex.cs:94-100`);
- the resume guard refuses any run that has an outcome
  (`RunResumptionService.cs:149`);
- the completion notifier closes its topic;
- `AnswerAsync` only resolves an awaiter that is parked in memory
  (`RunFacade.cs:210`).

So an answer that arrives after the timeout has nowhere to go.

**Inbound replay.** Comms acknowledges by eviction. A poll with cursor N deletes
rows with sequence ≤ N before it serves anything (`SqliteInboxStore.cs:111-122`
in Comms). AQueen keeps its cursor in memory and starts from `StartCursor = ""`
on every boot (`InboxConsumerOptions.cs:31`, `CommsInboxConsumer.cs:66`). After a
restart, AQueen therefore receives again every message it was handed but had not
yet acknowledged with a later poll: at-least-once delivery, where the replay
window is the last batch. Nothing dedupes that replay. A replayed `/goal` starts
a second run. A replayed `/answer` can resolve a *different* question if the
resumed run has meanwhile parked on a new one. Each inbound message carries a
stable `Guid Id` that Comms stores with the row (`InboundMessage.cs:12`,
`SqliteInboxStore.cs:79`), so the same row comes back with the same id.

## Forces

- **The executor runs one run at a time.** It drains a single-reader queue
  (`RunExecutionService.cs:13-14`, `RunQueue.cs:10`). A run parked on an owner
  question blocks every other run, which is why the pause exists (AB#518,
  `RunInputAwaiter.cs:65-68`). A resume must never re-park a run for the full
  answer timeout.
- **The journal is already the resume cursor.** `RunActivityAsync` replays a
  recorded result for each `(step, kind)` pair and otherwise runs the activity
  and records it (`IdeAnt.cs:1773-1792`). The `ask_owner` activity has a key like
  any other activity (`IdeAnt.cs:773-777`).
- **`outcome.json` means the run has ended.** The resume guard relies on it
  (`RunResumptionService.cs:130-149`). So does memory provenance, which treats a
  run with an outcome as a completed source (`MemoryProvenanceResolver.cs:37`).
- **Run routing is project-scoped.** A control only reaches runs bound to the
  channel it arrived on (`CommsInboxConsumer.cs:219-224`).
- **Comms does not know runs.** It creates a topic and returns a bare thread id
  (`TelegramForumTopicService.cs:16-40`). It stamps the thread id as the inbound
  `RunId` (`TelegramUpdateProcessor.cs:93-95`) and stores no run-to-topic
  mapping. A channel that is not a forum returns thread `0`
  (`TelegramForumTopicService.cs:27`), and AQueen stores that 0 as a real thread
  id (`RunChannelBinder.cs:129-131`).
- **The index migrates on startup.** It does so automatically
  (`Program.cs:69`), and additive migrations have precedent (`AddRunChannelId`,
  `AddProjects`).
- **Open PR #187 (AB#827/AB#828)** turns every run-status transition into a
  conditional update and adds a startup reconcile in `RunResumptionService`. This
  ADR assumes #187 lands first and reuses its compare-and-set transitions.

## Non-goals

- Multiple hosts or HA. In-process guards stay in-process
  (`RunExecutionService.cs:27-37`).
- Comms-side dedupe of Telegram updates. If Comms restarts and re-enqueues an
  update, the copy gets a new GUID (`InboundMessage.cs:12`), and AQueen cannot
  tell it is a copy. That is a Comms follow-up.
- A general suspend/resume control. `/control pause|resume` keep their current
  meaning, stop and status (`CommsInboxConsumer.cs:31-32`).
- Changing the Comms inbox cursor protocol or the Comms schema.
- Persisting a parked in-memory awaiter across a restart. A run parked when the
  host dies is interrupted. On resume it asks the question again live, which is
  today's behavior and unchanged.

## Decision

**Persist the Telegram binding and inbound receipts in the existing EF/SQLite run
index, through additive migrations. Make AwaitingInputTimedOut a first-class,
non-terminal `Paused` run state. Resume a paused run by writing the owner's
answer into the run's journal. Comms remains a transport only.**

### D1 — Where the maps live: the EF run index (a `RunBinding` table)

There is one binding row per bound run. It holds:

- the run id;
- the resolved channel key, never null, so "bound to the default channel" is
  explicit;
- the topic thread id, which is null when there is no topic (normalize the
  non-forum `0` to null);
- when the run was bound;
- when its completion notice was delivered;
- when its topic was closed.

The table has an index on `(channel, thread)` for inbound routing.

- **The row is the source of truth.** The in-memory `RunTopicMap`,
  `RunChannelMap` and owner-bound set become write-through caches. They are
  rebuilt at startup from the bindings of every run that is not finished
  (Pending, Running, Interrupted, Paused).
- **"Owner-bound and still active"** means a binding with no completion notice
  yet. It replaces both `_ownerRuns` and the routing role of `_runs`. `_runs`
  keeps only the per-run token source that the start path needs; it is not
  persisted.
- **Completion notices become exactly-once across restarts.** Delivering a
  notice sets the notified time. A startup reconcile, run after the resume scan,
  sends any notice that is missing for a finished, bound, un-notified run. It
  only looks back a bounded window, so an old database is not re-announced.
- **An interruption is not a completion.** When a host-shutdown cancellation
  marks a run Interrupted, the run keeps its binding and its open topic. Only a
  real terminal state, or a pause that expires (D3), notifies and closes the
  topic.

### D2 — Inbound idempotency and replay: receipts keyed by the Comms message id

- **Keep the cursor in memory and start from `""`.** Comms' ack-by-eviction is
  already the durable acknowledgement. A persisted AQueen cursor would add a
  second copy of the cursor that can drift from Comms' (for example after a Comms
  sequence reset) and silently skip messages.
- **Add an `InboxReceipt` table** that records each inbound message id with its
  kind, the run it resolved to, and when it was processed. A message whose id
  already has a receipt is acknowledged and skipped.
- **The commit point depends on the message kind:**

  | Kind | Receipt written | Delivery | Why |
  |---|---|---|---|
  | Goal | in the **same transaction** as the run insert | exactly once | a duplicate run is a duplicate side effect in a repo |
  | Answer | **before** the answer is resolved or written to the journal | at most once | losing an answer is safe (the run safe-pauses again); applying one twice to a different question is not |
  | Control | **after** handling | at least once | a duplicate stop or status only sends a second reply |

- **Receipts are pruned** after a retention window (default 7 days). The replay
  window is one poll batch, so even a short retention is enough.

### D3 — Resume semantics for AwaitingInputTimedOut

- **A pause is not an end.** When the IdeAnt stops with AwaitingInputTimedOut,
  the Queen skips critic review, grading, `outcome.json` and the acceptance
  record. It returns a pause result. The executor moves the run to a new
  **`Paused`** status (wire form `paused`). It records the paused step, the
  question, when the run paused, and when the pause expires. The pause ledger
  entry stays as it is, as evidence that the pause happened.
- **The owner is told, and the topic stays open.** The notice is posted in the
  run's topic: "Paused, waiting for your answer: …; reply here to resume before
  <expiry>". This is not a completion notice, and the binding remains active.
- **Who can resume.** Only the parties that can answer today, and only on the
  run's own channel:
  - The Telegram owner (Comms ChatId-only authz). The answer must resolve to the
    run through its **topic** or an **explicit run id**. The single-awaiter
    fallback never resumes a paused run, because paused runs can pile up and the
    "exactly one" rule (`IRunInputAwaiter.cs:34-42`) does not attribute safely
    across them.
  - The local web UI, through `AnswerAsync` (same-origin plus the localhost host
    guard from PR #170).
- **What resuming means.** Resuming means the owner supplies the answer:
  1. Write the answer into the run's journal as the `ask_owner` activity for the
     paused step. The journal entry is the durable commit point. If an entry is
     already there, the answer is a conflict.
  2. Compare-and-set the status from Paused to Pending, then enqueue.
  3. Journal replay walks back to the paused step. `ask_owner` replays the
     answer, with no new prompt and no park, and the run continues live. The
     executor stays free, and the existing ledger chain check (AB#754) and
     working-directory policy check (AB#809) run before the re-drive.

  A resume with no answer, which would ask again live, is out of scope for v1:
  it would re-park the serial executor. The `AnswerAsync` order becomes: resolve
  a parked awaiter, else resume a paused run, else conflict.
- **TTL.** The pause TTL is a per-project setting, default 7 days. An expired pause
  becomes `Stopped` with the reason `PauseExpired`, and the run then gets its
  completion notice and its topic is closed. Expiry is enforced in three places:
  - lazily, on any answer;
  - by the startup scan;
  - by a light periodic sweep, so the topic closes on time.
- **Cancel.** The owner can stop a paused run (via `/control stop` or the HTTP
  cancel endpoint). This moves it to `Stopped` and closes the topic.
- **How this fits with `RunResumptionService`:**
  - Paused runs are **not** re-enqueued at startup, since that would only re-park
    them. The scan does rehydrate their bindings, so an answer that arrives after
    a restart still routes.
  - One exception: a paused run whose `ask_owner` answer is already in the
    journal is re-enqueued. That case is a crash between steps 1 and 2 above, and
    re-enqueuing makes the resume itself crash-safe.
  - The scan also expires pauses that are past their TTL.
  - For an ordinary resumed run (Running or Interrupted), the scan now restores
    the **full** binding (channel, topic, owner-bound) instead of the channel
    alone, which fixes the lost completion notice.
- **Workspace drift.** At pause time, a fingerprint of the working tree is
  recorded (git HEAD plus a hash of the dirty tree). On resume, a mismatch
  **refuses** the resume with an owner-visible reason. A replayed model context
  that believes stale file contents is exactly the "incorrect resume" incident
  that ADR-0014's tripwire counts. The owner confirmed this policy (see Owner
  decisions). Gitignored files are outside the fingerprint: changing one never
  refuses a resume. The fingerprint is bounded (5,000 changed files, 50 MB of
  changed content); a tree past either cap cannot be verified, and the resume is
  refused with that reason. A run paused without a fingerprint can never be
  resumed: its pause notice and every reply say so and tell the owner to stop
  and restart it.
  *Amended (AB#851):* the fingerprint no longer asks git. It hashes every file
  under the working dir except build output (`BuildArtifactDirs`, `.git` among
  them), plus every file of the git dir (and its common dir) that can change what
  this worktree resolves, builds or commits: HEAD, refs, packed-refs, reftable,
  index, config, info and hooks. Object stores are content-addressed (a commit is
  built from the hashed tree and index); reflogs, `FETCH_HEAD`, loose
  `refs/remotes` and other worktrees' `worktrees/<name>` state are left out, so a
  fetch or a sibling worktree's detached work does not refuse a resume. Git index flags, `info/exclude`, `.gitignore` and `core.worktree` live
  in the agent-writable repo and could hide an edit; their files are hashed,
  never trusted. A link inside the tree is recorded by its target; one that
  leaves the tree or lands in skipped build output, any link in the git dir, and
  any file that exists but cannot be read make the tree unverifiable. So an edit
  to a gitignored file, a branch move and a HEAD move over identical files all
  refuse a resume; an empty directory does not. The caps cover the whole tree
  and git dir, so they are raised to 200,000 entries and 2 GB of content. Runs
  paused before this change hold the old git-based fingerprint and fail closed
  on resume.
  *Amended (AB#879):* build output is cleared, not hashed: compiled output survives
  a no-op or incremental build (a planted `obj/*.nuget.g.targets`, an
  `obj/<cfg>/<tfm>/*.AssemblyInfo.cs` recompiled without being regenerated, a
  same-size, same-time `bin/` dll swap). So once the fingerprint matches, a resume
  deletes every `bin/` and `obj/` under the working tree before the run is queued
  to build (links are removed, never followed; the other build directories such
  as `node_modules/` are not entered). A delete that fails refuses the resume and
  the run stays paused. The repo config (each git dir's `config` and
  `config.worktree`) is parsed without git: a `core.hooksPath`, `include.path`,
  `includeIf.<cond>.path`, `core.attributesFile` or `core.excludesFile` that
  resolves outside the walked tree and the hashed part of the git dir (`~` is
  `%HOME%`, else `%USERPROFILE%`), a config that does not parse, or one holding a
  NUL byte refuses. An included file inside that set is read and checked the same
  way; an include inside it refuses. The owner is told which pointer or link
  refused (in the pause notice, and in the reply to a resume refused then); the
  cause is not stored with the pause, so later replies list every possible cause.
  *Amended (AB#887):* the fingerprint check and the purge run when the resume is
  accepted and again when the executor picks the run up, right before it claims
  it. A resumed run can wait behind a long run in the serial executor, and after
  a restart the startup scan requeues a Pending run with a journaled answer
  (`RunResumptionService`); code that escaped its job could change the tree in
  that window. So the pause (step, question, expiry, fingerprint) stays on the
  Pending row until the claim, and a tree that changed or build output that
  cannot be cleared puts the run back to Paused (not Failed), with the reply a
  refused resume gives, in the run's topic; its journaled answer stays, so the
  next answer resumes with it. What this covers: tree changes made, and
  finished, while the run waited in the queue or across a restart, before the
  claim. What it does not cover: an escaped process still alive that writes
  after the check, before the run's first build (for example one woken by the
  purge's own deletes). That is the fingerprint TOCTOU that only ADR-0024
  Phase 3 (run code under its own identity) closes. Residual: the claim clears
  the pause, so a host shutdown right after it leaves the run Running or
  Interrupted with no pause, and the startup scan re-drives that run
  (`RunResumptionService`) with no tree check; that path never had one.
  Criterion commands run with `--no-build` /
  `--no-restore` dropped, so a cleared tree is built before it is tested.
  Residuals (AB#887): `node_modules/` is not cleared, and node test runners load
  code from it; config keys that run commands (`core.fsmonitor`, `filter.*`,
  `core.sshCommand`, `alias.*`) are not checked.
- **Notice delivery.** Pause and completion notices are at-least-once: a crash
  between the send and the record of it, or the narrow window where a pause and
  the sweeper's owed-notice retry both send, can deliver one twice; neither is
  ever silently dropped.

### Who knows what (AQueen ↔ Comms ↔ Telegram)

| Fact | AQueen | Comms | Telegram |
|---|---|---|---|
| AQueen run id (ULID) | **owns**; persisted in Run | opaque correlation on topic-create only; not stored as a mapping | short id in the topic name only |
| Channel key | stores the per-run binding (ordinal round-trip) | **owns** the key → chat id config; stamps the key on every inbound message | — |
| Chat id / owner identity | — | **owns** (ChatId-only authz) | attests the sender's chat id |
| Topic thread id | **owns** run ↔ (channel, thread); persisted in RunBinding (this ADR) | creates and closes the topic; stamps the thread id on inbound messages | **mints** it; holds open/closed state |
| Inbound message id (GUID) | idempotency key; persisted in InboxReceipt (this ADR) | **mints** it at enqueue; stores it with the row | — |
| Inbox sequence / cursor | in memory only | **owns**; durable (Sqlite store); acks by eviction | getUpdates offset (Comms-internal) |
| /goal correlation key | ignored after start | **mints** it (`NewRunId`) | — |
| Run status, pause, question, TTL, expiry | **owns** | — | — |
| Owner's answer to a paused run | **owns** its durability (journal entry) | carries it (inbox row, evicted after ack) | the owner types it |
| Completion-notified time | **owns** | — | — |
| HITL approval requests | consumer | **owns** durably (Comms ADR-0003) | inline keyboard |

The boundary rule is that Comms never learns AQueen run semantics: not status,
not pauses, not the run ↔ topic mapping. AQueen never learns chat ids.

## Consequences

- (+) After a restart, `/control` and `/answer` inside a topic still resolve, and
  resumed runs report completion in their own topic, exactly once.
- (+) A replayed `/goal` or `/answer` after a restart is a no-op, not a second
  run or a misrouted answer.
- (+) An owner can answer a timed-out question hours or days later. Because the
  answer goes in through the journal, the resume costs no executor time until the
  answer exists.
- (+) The vestigial `_runs` routing role and the WorkingDir reverse-map fallback
  both shrink. The binding row is a single explicit fact.
- (−) **Two additive migrations** (`RunBinding`, then `InboxReceipt` plus the
  pause columns), applied automatically at boot. A failed migration blocks
  startup, as with every migration before it.
- (−) **Public wire change.** `RunStatus` gains `paused`. The web UI,
  `AQueenHelper` consumers and any dashboard filters must accept it.
- (−) **Engine contract change.** A pause no longer produces `outcome.json`, the
  critic review, or the acceptance record. Tests that pin "AwaitingInputTimedOut
  → Stopped outcome" (`IdeAntAskOwnerTests.cs:95-105`) change on purpose.
- (−) The ledger of a resumed run holds two entries for the paused step: the
  pause, then the answer. Anything that reads the ledger as one row per step
  (the UI step table, progress pings) must treat it as an event log.
- (−) Binding writes add a database round trip to each bind and notify. This is
  negligible at single-operator volume.

## Alternatives considered

**B — The run tree on disk (a binding file and a pause file under
`runs/<runId>/`). Runner-up.** It needs no migration, and the pause record sits
next to the journal it refers to. It loses for three reasons:

- Inbound routing needs the reverse lookup `(channel, thread) → run`, which would
  mean scanning every run directory or keeping a second index anyway.
- Goal dedupe cannot be atomic with run creation, because the run is created in
  the database.
- Delivery bindings are not execution truth. ADR-0006 keeps the run tree for the
  execution-truth spec. Mixing in mutable, unsigned delivery state beside
  HMAC-chained ledgers blurs what "tamper-evident" covers.

Migration risk is nil, but there is format risk: a new per-run file that every
run-tree consumer and archive has to tolerate.

**C — Comms as the source of truth (Comms stores run ↔ topic, owner-bound runs
and pauses; AQueen queries it). Ruled out.**

- Comms stores no such mapping today. This would need a new cross-repo API and a
  Comms schema migration: two deployments with version skew.
- AQueen's ability to route a completion would then depend on Comms being up at
  that moment.
- Comms would learn AQueen run semantics, which crosses the boundary in the table
  above.

Comms already owns the one piece of state it should own, the inbox ack, and D2
relies on it.

**D — Derive everything at startup from existing data; no schema change. Ruled
out as the end state.** The idea: re-register every non-finished run that has a
`Run.ChannelId` as owner-bound, and fall back to the chat root because the topic
is lost. It is cheap. But it cannot recover topics, cannot tell a null default
channel from "unbound", does nothing for replay or for pauses, and would announce
HTTP runs that set a channel but were never bound. Its one good idea, rebuilding
caches at startup, is part of D1.

**Pause variant — keep writing `outcome.json` at the pause and archive it on
resume. Ruled out.** It would retract an "ended" fact that memory provenance
(`MemoryProvenanceResolver.cs:37`) and the sealed acceptance record may already
have consumed. It is simpler not to emit an end until the run has actually ended.

## Phased plan

Each phase ships and reverts on its own.

1. **Durable binding.** Add the `RunBinding` migration. The binder writes the
   binding row as well as the in-memory maps. Startup rehydrates the caches for
   all non-finished bound runs. Completion notices record when they were sent,
   and a startup reconcile sends missed ones. A host-shutdown interruption keeps
   the topic open. The topic-0 value is normalized to null.
   *Verifiable:* a kill-and-restart integration test shows that an in-topic
   `/control status` resolves after the restart, and that the resumed run's
   completion notice arrives once, in its topic.
   *Pending:* replay and pause.
2. **Inbound idempotency.** Add the `InboxReceipt` migration and the commit
   points per kind from D2, plus pruning.
   *Verifiable:* replaying the same poll batch after a simulated restart creates
   no second run, and an answer never resolves twice.
   *Pending:* pause.
3. **Resumable pause.** Add the `Paused` status and pause columns (in the phase 2
   migration or its own). Then:
   - the Queen short-circuits on a pause;
   - the owner gets a pause notice in the open topic;
   - resume writes the answer into the journal and then does a conditional
     enqueue, through both Telegram and `AnswerAsync`;
   - the TTL is enforced by the sweep, the startup scan and lazily;
   - a paused run can be cancelled;
   - the drift fingerprint refuses a resume on mismatch.

   *Verifiable:* an IdeAnt durability test shows that an answer written into the
   journal for step N replays without parking. A live Telegram smoke, which is
   required because this is the third PR on this path: ask, let it time out,
   restart the host, answer in the topic, and the run finishes in the same topic.

## Risks

- **Overlap with PR #187.** It edits `RunResumptionService` and `EfRunIndex`
  transitions. *Mitigation:* phases 1 and 3 start only after #187 merges, and the
  Paused transitions use its conditional-update primitive.
- **Downgrade after a `Paused` row exists.** An older binary cannot parse the
  status string, so its startup scan throws on read. *Mitigation:* the reversal
  step first rewrites Paused rows to Stopped with the reason `PauseExpired`, then
  rolls the binary back.
- **The owner may not be able to post in a closed topic** (needs confirmation;
  it depends on the owner's admin rights in the group). D1 and D3 sidestep this
  by keeping the topic open until a real end.
- **Comms InMemory store.** A Comms restart resets the sequence while AQueen's
  in-memory cursor stays high, and AQueen silently misses messages until it
  restarts. This is pre-existing. The default store is Sqlite
  (`InboxStoreExtensions.cs:23-38` in Comms). *Mitigation:* flag it as a Comms
  follow-up. It is not fixed here.
- **Queen review cost.** Skipping critic review and grading at a pause is assumed
  to be a pure saving. Needs confirmation that no downstream step depends on a
  Stopped outcome existing for paused runs.

## Owner decisions (2026-10-20)

The owner accepted the recommendation as written. That includes the two
migrations applied automatically at boot and the new public `paused` value of
`RunStatus`. The open questions were answered as follows:

1. **Pause TTL.** The TTL is a **per-project setting, default 7 days**.
2. **Drift policy.** If the working tree changed while the run was paused,
   **refuse** the resume.
3. **Explicit-id answers from Telegram.** **Yes.** Comms' `/answer` will accept a
   run short id, so a paused run in a non-forum chat can be resumed from the
   phone. This is a Comms-side follow-up (below). Until it ships, such a run can
   be resumed only from the web UI.
4. **Missed-completion lookback.** The startup reconcile sends missed completion
   notices for runs that ended in the **last 24 hours**.

**Sequencing.** Implementation waits until PR #187 (AB#827/AB#828) has merged.

## Comms follow-ups (out of scope here)

- **Short-id `/answer`.** The Comms `/answer` parser accepts a run short id and
  forwards it so AQueen can resolve the run by explicit id (owner decision 3).
  *Shipped (AB#840):* Comms reports the leading token as a `RunShortId` hint and
  keeps `Text` verbatim. `CommsInboxConsumer` prefix-matches the hint against the
  active runs on the channel. A single match is resolved with the id stripped,
  several matches get a reply listing them, and a hint that matches no run is
  treated as ordinary answer text. No `Paused` status exists yet, so the active
  set does not include durably paused runs.
- **In-memory inbox restart gap.** With `Store=InMemory`, a Comms restart resets
  the inbox sequence while AQueen's in-memory cursor stays high. AQueen then
  silently misses messages until it restarts itself. The default Sqlite store is
  not affected (`InboxStoreExtensions.cs:23-38`).
- **Re-delivered Telegram updates.** If Comms restarts and re-enqueues a Telegram
  update, the copy gets a new GUID (`InboundMessage.cs:12`), so AQueen's receipts
  cannot dedupe it.

## Reversal

Low to medium cost. Phases 1 and 2 are additive tables behind write-through
caches. Reverting the code leaves unused tables, and a down-migration drops them,
losing only bindings and receipts. Phase 3 is the one-way-ish part: it changes
the wire `RunStatus` and the engine's pause contract. To reverse it, rewrite
Paused rows to Stopped, restore "pause writes an outcome", and drop the column.
Runs paused at that point lose their ability to resume, which is today's
behavior.
