# Multi-trial bake-off operator playbook (AB#6)

The bench needs the engine + model swapped between each of the 4 batches.
This page is the copy-paste recipe per config.

## Per-fixture goal override (AB#44)

`run-bench.ps1` accepts a `-Goal` parameter; the default is `"Make the failing
tests pass. Do not modify any file under tests/."`. That default is wrong for
ambiguous-goal fixtures (ADR-0010 P3) where no failing test ships visibly.

For those fixtures, the goal lives in `tests/Fixtures/<Fixture>/aqueen-fixture.json`
under the optional `goal` field. The bench POSTs the fixture's `goal` instead
of `-Goal` for that trial; `-Goal` still applies to fixtures without an
override. Each batch JSON records `goalSource: 'fixture' | 'default'` per
trial so the dispatch is auditable.

Affected fixtures today: `AmbiguousNegativeHandling`. Do NOT pass a custom
`-Goal` and assume it reaches that fixture — it won't.

## Common steps between batches

Bench hosts MUST be started through `tools\bench\start-bench-host.ps1`, never
with `dotnet run` or the launch profile. The shipped appsettings point
CommsClient at the owner's live Comms (`localhost:5113`), so every `ask_owner`
would page the owner and park the run queue (AB#715). The launcher:

- runs the built `AQueenApp.dll` on its own port with its own `-HostDir`
  (runs\, memory\, aqueen.db);
- points Comms at a dead endpoint and keeps the inbox consumer off;
- never touches the live host on :5000.

Build once first: `dotnet build D:\git\AQueenApp\AQueenApp.slnx -c Debug -p:NuGetAudit=false`.

1. **Stop the previous bench host:** `& D:\git\AQueenApp\tools\bench\start-bench-host.ps1 -Stop -HostDir <its host dir>`.
   This stops only the process the launcher recorded.
2. **Stop the previous inference server** (llama-server window: Ctrl-C; Ollama can stay up always).
3. **Start the next inference server** per the section below.
4. **Start the bench host** with the launcher line of that config. It returns
   once `/health` is green.
5. **Run the bench** with the `-ApiBase` / `-RunsRoot` / `-MemoryStorePath` / `-HostCommsUrl`
   line the launcher printed. `-ApiBase` is required. The live host
   (`localhost:5000`) is refused unless you pass `-AllowLiveHost`, which warns loudly.

Run the launcher in a terminal, or redirect its output to a file; do not pipe
it, because the host inherits the pipe.

## Batch configs

### B1 — `qwen25coder-ollama` (baseline, Ollama)

Inference server: Ollama already running on `:11434` (no special launch).

```powershell
& D:\git\AQueenApp\tools\bench\start-bench-host.ps1 -Port 5101 -HostDir D:\bench\b1\host -Provider ollama -Model qwen2.5-coder:7b
```

Bench:
```powershell
pwsh -NoProfile -File D:\git\AQueenApp\tools\bench\run-bench.ps1 -Config qwen25coder-ollama -Trials 5 `
  -ApiBase http://localhost:5101 -RunsRoot D:\bench\b1\host\runs -MemoryStorePath D:\bench\b1\host\memory\store.jsonl
```

### B2 — `xlam2-spec` (llamacpp, xLAM-2 + Llama-3.2-1B draft)

Inference server:
```powershell
D:\tools\llama.cpp\bin\llama-server.exe `
  -m  D:\tools\llama.cpp\models\Llama-xLAM-2-8B-fc-r-Q4_K_M.gguf `
  --spec-draft-model D:\tools\llama.cpp\models\Llama-3.2-1B-Instruct-Q8_0.gguf `
  --chat-template-file D:\tools\llama.cpp\templates\xlam2.jinja `
  -ngl 999 -ngld 999 --spec-draft-n-max 16 `
  --jinja -fa on --port 8080 -c 8192
```

AQueen:
```powershell
& D:\git\AQueenApp\tools\bench\start-bench-host.ps1 -Port 5102 -HostDir D:\bench\b2\host -Provider llamacpp -Model xlam2-spec `
  -ExtraEnv 'LlamaCppSettings__BaseUrl=http://localhost:8080'
```

Bench:
```powershell
pwsh -NoProfile -File D:\git\AQueenApp\tools\bench\run-bench.ps1 -Config xlam2-spec -Trials 5 `
  -ApiBase http://localhost:5102 -RunsRoot D:\bench\b2\host\runs -MemoryStorePath D:\bench\b2\host\memory\store.jsonl
```

### B3 — `qwen25coder-bart-spec` (llamacpp, bartowski qwen2.5-coder-7b + 0.5B draft)

Inference server:
```powershell
D:\tools\llama.cpp\bin\llama-server.exe `
  -m  D:\tools\llama.cpp\models\qwen2.5-coder-7b-bartowski-q4km.gguf `
  --spec-draft-model D:\tools\llama.cpp\models\qwen2.5-coder-0.5b-instruct-q8_0.gguf `
  -ngl 999 -ngld 999 --spec-draft-n-max 16 `
  --jinja -fa on --port 8080 -c 8192
```

AQueen:
```powershell
& D:\git\AQueenApp\tools\bench\start-bench-host.ps1 -Port 5103 -HostDir D:\bench\b3\host -Provider llamacpp -Model qwen25coder-bart-spec `
  -ExtraEnv 'LlamaCppSettings__BaseUrl=http://localhost:8080'
```

Bench:
```powershell
pwsh -NoProfile -File D:\git\AQueenApp\tools\bench\run-bench.ps1 -Config qwen25coder-bart-spec -Trials 5 `
  -ApiBase http://localhost:5103 -RunsRoot D:\bench\b3\host\runs -MemoryStorePath D:\bench\b3\host\memory\store.jsonl
```

### B4 — `qwen3-8b-spec` (llamacpp, Qwen3-8B + Qwen3-0.6B draft)

Inference server:
```powershell
D:\tools\llama.cpp\bin\llama-server.exe `
  -m  D:\tools\llama.cpp\models\Qwen3-8B-Q4_K_M.gguf `
  --spec-draft-model D:\tools\llama.cpp\models\Qwen3-0.6B-Q8_0.gguf `
  -ngl 999 -ngld 999 --spec-draft-n-max 16 `
  --jinja -fa on --port 8080 -c 8192
```

AQueen:
```powershell
& D:\git\AQueenApp\tools\bench\start-bench-host.ps1 -Port 5104 -HostDir D:\bench\b4\host -Provider llamacpp -Model qwen3-8b-spec `
  -ExtraEnv 'LlamaCppSettings__BaseUrl=http://localhost:8080'
```

Bench:
```powershell
pwsh -NoProfile -File D:\git\AQueenApp\tools\bench\run-bench.ps1 -Config qwen3-8b-spec -Trials 5 `
  -ApiBase http://localhost:5104 -RunsRoot D:\bench\b4\host\runs -MemoryStorePath D:\bench\b4\host\memory\store.jsonl
```

## After all 4 batches

```powershell
pwsh -NoProfile -File D:\git\AQueenApp\tools\bench\aggregate.ps1 `
  -ConfigOrder xlam2-spec,qwen25coder-bart-spec,qwen25coder-ollama,qwen3-8b-spec
```

NOTE: when invoking via `pwsh -File`, array args must be comma-separated
WITHOUT spaces. `-ConfigOrder a, b, c, d` leaks tokens into `-Batches`
due to a `pwsh -File` arg-binding quirk; `-ConfigOrder a,b,c,d` is parsed
correctly by the script's defensive splitter.

Writes `tools\bench\results\aggregate.md`. That feeds the new dated section in `docs/05-progress.md`.
