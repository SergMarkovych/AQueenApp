# Local HITL loop: Comms + AQueenApp + Claude Code

Bring up the human-in-the-loop approval path end-to-end on one machine. Three actors talk to **one Comms service on `http://localhost:5113`** (canonical port, AB#549/AB#550):

- **Comms** — hosts the approval API + Telegram bridge. The hub.
- **AQueenApp** — consumes Comms via `CommsClient` to gate side-effecting actions (`CommsApprovalGate`).
- **Claude Code** — the `comms-approval-gate.ps1` PreToolUse hook routes destructive shell commands to Comms for approval.

```
Claude Code hook ─┐
                  ├─► Comms (5113) ─► Telegram ─► human taps Confirm/Deny
AQueenApp gate ───┘        ▲                              │
                          └──────── answer polled back ───┘
```

## 1. Prerequisites

- .NET 10 SDK (`dotnet --version` → 10.x).
- A Telegram bot token + chat id (for the approval messages).
- Repos at `D:/Git/Comms`, `D:/Git/AQueenApp`, `D:/Git/.claude`.

## 2. Start Comms (port 5113)

1. Create `Comms/CommsApp/appsettings.Development.json` (gitignored) from `appsettings.Development.example.json`. Fill in: Telegram bot token, chat id, `Comms:SigningKey`, and `Comms:ApiKey` (use the documented local placeholder `dev-local-comms-key`).
2. Run it:
   ```powershell
   D:/Git/Comms/run-local.ps1          # defaults to http://localhost:5113
   ```
   Leave it running; Ctrl+C stops it. SQLite state (`comms-pending.db`, `comms-inbox.db`) persists across restarts.

## 3. Wire AQueenApp to Comms

Tracked defaults are already correct as of AB#549/AB#550:

| Key (`AQueenApp/appsettings.json`) | Value |
|---|---|
| `CommsClient:BaseAddress` | `http://localhost:5113` |
| `CommsClient:ApiKey` | **must equal** `Comms:ApiKey` (else 401 / fail-closed) |
| `Approval:RequireApprovalForActionKinds` | empty = gate off; set e.g. `["edit_file","shell_command"]` to arm. Listing `edit_file` or `replace_in_file` also gates `create_file` (AB#867); listing `create_file` alone does not gate the edit tools |
| `Approval:ChannelId` / `PolicyName` | per your Comms channel/policy |

AQueen's own launch profile defaults to `5001`/`7001`, which collides with a default-profile Comms — so launch AQueen on a distinct port:
```powershell
dotnet run --project D:/Git/AQueenApp/AQueenApp --no-launch-profile --urls http://localhost:5000
```
Open it as `http://localhost:5000`. Any other host name, the machine name included, gets 400 (`AllowedHosts` is loopback only, AB#866).

## 4. Arm the Claude Code hook

The hook reads its base address from `D:/Git/.claude/hooks/approval-rules.json` (`baseAddress: http://localhost:5113`; fallback in `comms-approval-gate.ps1` is also `5113`). Arming is via a toggle file:

```powershell
# this session only:
New-Item "D:/Git/.claude/.approval-mode.$($env:CLAUDE_CODE_SESSION_ID.Substring(0,8))" -ItemType File
# or fleet-wide:
New-Item D:/Git/.claude/.approval-mode -ItemType File
```

For auth the hook sends `X-Comms-Api-Key`, preferring the `COMMS_API_KEY` env var and falling back to the `apiKey` field in `approval-rules.json`. **Caveat (verified AB#549):** in local dev the `COMMS_API_KEY` User env var is often *not* propagated into the hook's child process, so the `apiKey` field in `approval-rules.json` is the load-bearing value — set it (and `Comms:ApiKey`) to the same key (`dev-local-comms-key` locally). A blank `apiKey` with an unpropagated env var produces 401s. The next destructive command (e.g. `git push`, `rm -rf`) POSTs to Comms and blocks on the Telegram answer.

## 5. Verify the loop

- **AQueen path:** run a goal that forces an `ask_owner`; AQueen posts to Comms → Telegram, blocks until you answer. (Deeper smoke: `ab453-multirun-answer-smoke.md`.)
- **Claude path:** with the hook armed, issue a gated command; confirm the Telegram prompt arrives and your Confirm/Deny decides the tool call.

## 6. Telegram v1: one-command bring-up (AB#806)

Sections 2-3 in one step. Prereqs: Comms' `appsettings.Development.json` filled in (section 2) and the ledger HMAC key in the host-only store (runs fail closed without it).

**Ledger key (ADR-0024 D3).** The key lives in a DPAPI CurrentUser store at `%LOCALAPPDATA%\AQueen\secrets`, ACL'd to your user only. Move it there once from the old `AQUEEN_LEDGER_HMAC_KEY` **User** env var:

```powershell
./scripts/migrate-ledger-key.ps1          # store it, re-verify every chained ledger with the stored key, then delete the User env var
./scripts/migrate-ledger-key.ps1 -Init    # new host with no key anywhere: generate one straight into the store
```

The migration deletes nothing unless the stored key verifies every chained ledger under `AQueenApp/runs` (it prints the count; a ledger chained with another key aborts it) (`-RunsRoot` to point elsewhere, `-AllowNoLedger` for a host that never wrote one). Re-running it is safe. Restart shells started before it: they still hold the old copy. Until you migrate, `run-local.ps1` still injects the User env var and warns. With `GovernanceLanes:RunCodeIsolationAttested=true` the host refuses to start while the key is in its environment, persisted in the User or Machine env scope, or missing from the store. Limit: code running as your own user can still decrypt the store; Phase 3 (a separate run identity) closes that.

```powershell
./scripts/run-local.ps1 -DefaultWorkingDir D:/Git/SomeRepo                    # claude-cli (sonnet, $5 / 15 min budget)
./scripts/run-local.ps1 -DefaultWorkingDir D:/Git/SomeRepo -Provider ollama   # qwen2.5-coder:14b
```

Runs may only work inside `-AllowedWorkingRoots` (`RunWorkspace:AllowedWorkingRoots`, AB#809; default: just `-DefaultWorkingDir`). A `/goal`, UI or API run whose working dir is outside every root is refused (`ERRRUN004`, HTTP 400); a working dir that is (or sits under) a symlink/junction leading outside every root counts as outside (links inside the working dir are not covered yet, tracked separately); resumed runs are re-checked before they are re-driven. To allow more repos: `./scripts/run-local.ps1 -DefaultWorkingDir D:/Git/SomeRepo -AllowedWorkingRoots D:/Git/SomeRepo, D:/Git/OtherRepo`.

It starts Comms via its own `run-local.ps1` on 5113 (or reuses a healthy one; logs go to `%TEMP%/aqueen-run-local/`), builds and starts AQueen on `http://localhost:5000` with the inbox consumer on (`-ChannelId`, default `approvals`), waits for both `/health`, and prints the commands. The Comms admin key is read from Comms' `appsettings.Development.json` (`Comms:ApiKey`) and is never printed. Ctrl+C stops AQueen and the Comms it started.

In the Telegram chat for that channel:

| Send | Where | You get back |
|---|---|---|
| `/goal <what to do>` | main chat | `Started run <id8> on: <goal>` plus a new forum topic `Run <id8>: <goal>` |
| (nothing) | run topic | a ping per `InboxConsumer:ProgressIntervalSeconds` (default 60, 0 = off) only when the run took a new step: `step 12: replace_in_file src/X.cs - verification Fail` |
| `/answer <text>` | run topic | resumes the run waiting on that question (outside a topic: only when exactly one run is waiting) |
| (nothing) | run topic | `Run <id8> paused, waiting for your answer: <question>` when a question timed out; the run is paused, not ended, and `/answer <text>` in the topic still resumes it until the pause expires (default 7 days; refused if the repo changed meanwhile). Smoke: `ab807-paused-resume-smoke.md` |
| `/control status` | run topic | `Run <id>: Running on: <goal>.` |
| `/control stop` | run topic | `Run <id> stopped.`, then the completion notice |
| `/control status\|stop` | main chat | applies to the single active run; with 2+ active runs nothing happens and you get the list of runs, so resend inside the right topic |
| (nothing) | main chat | `Run <id8> finished: <status> - <verdict>` when the run ends; its topic is closed |

Runs started from the UI/API report to Telegram the same way when `POST /api/runs` carries `"channelId": "approvals"`; without a `channelId` they stay silent as before.

**API token (AB#862).** The host creates its API token on first start in the same host-only store (`AQUEEN_API_TOKEN.dpapi`); every `/api` call needs `Authorization: Bearer <token>`. Open the UI at `http://localhost:5000` as before (the page carries the token; reload it after a rotation). From a script: `. ./scripts/AQueenApiToken.ps1; Invoke-RestMethod http://localhost:5000/api/runs -Headers (Get-AQueenApiHeaders -ApiBase http://localhost:5000)` (it refuses any non-loopback `-ApiBase`). Rotate: stop the host, delete `%LOCALAPPDATA%\AQueen\secrets\AQUEEN_API_TOKEN.dpapi`, start it again. Same limit as the ledger key: code running as your user can still read it, until Phase 3.

## Notes

- After an AQueen restart, Comms hands back the last batch of messages it had already delivered. AQueen keeps a receipt per message id (`InboxReceipt` table, kept `InboxConsumer:ReceiptRetentionDays`, default 7) and skips a message it already handled, so a replayed `/goal` starts no second run and a replayed `/answer` is not applied twice.
- Port is **5113 everywhere** — if you see `5080`/`5001` in any config, it predates AB#549/AB#550; fix it to 5113.
- All three actors must share the same `ApiKey`; a mismatch fails closed (401), it does not fall open.
- **Compile clarifies (ADR-0022, `ContractCompiler:Mode=Live`) must go to private owner chats.** A compile clarify accepts its answer only from the run's owner channel: the channel it is bound to, or `InboxConsumer:ChannelId` for an unbound run. Comms reports no sender id, so the channel is the only identity check. In a group bound to a channel, any member could answer and steer the compiled contract. Bind runs only to private one-to-one chats with the owner, and set `InboxConsumer:ChannelId` to one before using Live. With an empty `ChannelId`, an HTTP-started Live run cannot be clarified and stops on `clarify_timeout`. A clarify that cannot be sent at all (Comms unreachable) stops at once on `clarify_undeliverable` instead; nothing is guessed in either case. `POST /api/runs/{id}/answer` returns 403 for a compile clarify. Checking the Telegram `from.id` of the sender is a follow-up.
- `ContractCompiler:Mode=Live` also requires the ledger HMAC key (host-only store, or the `AQUEEN_LEDGER_HMAC_KEY` env var before migration); without it the host refuses to start.
