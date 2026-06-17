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
| `Approval:RequireApprovalForActionKinds` | empty = gate off; set e.g. `["edit_file","shell_command"]` to arm |
| `Approval:ChannelId` / `PolicyName` | per your Comms channel/policy |

AQueen's own launch profile defaults to `5001`/`7001`, which collides with a default-profile Comms — so launch AQueen on a distinct port:
```powershell
dotnet run --project D:/Git/AQueenApp/AQueenApp --no-launch-profile --urls http://localhost:5000
```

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

## Notes

- Port is **5113 everywhere** — if you see `5080`/`5001` in any config, it predates AB#549/AB#550; fix it to 5113.
- All three actors must share the same `ApiKey`; a mismatch fails closed (401), it does not fall open.
