---
status: active
app: AQueenApp
feature: AB#807 phase 3 — Paused status and resumable pause (ADR-0021 D3)
created: 2026-10-21
last-updated: 2026-10-21
purpose: the live Telegram smoke ADR-0021 requires for phase 3 (the third PR on this path). The automated suite proves the pieces (PausedRunResumeTests, IdeAntPauseResumeTests); only this proves the real round trip — a timed-out question, a host restart, an answer typed in the run's topic, and the run finishing in that same topic.
audience: the owner. It costs model calls and sends real Telegram messages, so no agent or CI runs it.
---

# AB#807 phase 3: paused-run resume smoke

## 0. What passes

ask -> the question times out -> the run is `paused` (no outcome, topic open) -> restart the host -> `/answer` inside the run's topic -> the run resumes from the paused step and finishes, with its completion notice in the same topic, and the topic closes.

## 1. Prerequisites

Everything in `local-hitl-loop.md` section 6 (Comms `appsettings.Development.json`, the ledger HMAC key in the host-only store (`./scripts/migrate-ledger-key.ps1`), a forum supergroup whose bot can manage topics). The run's working dir must be a git repo you do not touch during the smoke: a resume is refused when the working tree changed since the pause.

## 2. Procedure

1. Start the loop with a short answer timeout, so the question pauses within a minute:
   ```powershell
   $env:InboxConsumer__AnswerTimeoutSeconds = '60'
   ./scripts/run-local.ps1 -DefaultWorkingDir D:/Git/SomeRepo
   ```
2. In a second shell, start the run and wait for the pause:
   ```powershell
   ./scripts/smoke-paused-resume.ps1 -Phase Start -WorkingDir D:/Git/SomeRepo
   ```
   The script prints the run id, the question and the pause expiry. In Telegram, the run's topic shows the question, then `Run <id8> paused, waiting for your answer: ...`. Whether the model asks at all is model-dependent; if the run ends without pausing, the script says so, so run Start again.
3. Ctrl+C the first shell (the host) and start it again with the same two commands from step 1. AQueen log: `Restored the binding of paused run <id>; it waits for the owner's answer until <expiry>.`
4. In Telegram, inside the run's topic, reply `/answer <your choice>`. Expect `Resuming run <id8> with your answer.` in the topic.
5. Verify:
   ```powershell
   ./scripts/smoke-paused-resume.ps1 -Phase Verify
   ```

## 3. Pass / fail

**PASS**, all of:
- Step 5 prints `PASS` (the paused step's ledger holds the pause, then your answer, and the run ended).
- In Telegram, the `Resuming ...` reply and the `Run <id8> finished: ...` notice are both inside the run's topic, and the topic is closed.
- No second question for the same step was posted after the restart (the answer replayed from the journal; the run did not park again).

**FAIL**, any of:
- `Run <id8> cannot resume: its working tree changed while it was paused` — something edited the repo between the pause and the answer. Restore it and answer again; it is a smoke-setup failure, not a product failure, unless nothing changed.
- `Answer for run key ... matched no awaiting run` in the AQueen log after step 4 — the answer did not route to the paused run.
- The completion notice lands outside the topic, or never arrives.

## 4. Cleanup

`Remove-Item $env:TEMP/aqueen-smoke-paused-resume.json`. A run left paused stops by itself after its pause TTL (default 7 days), or stop it with `/control stop` in its topic.
