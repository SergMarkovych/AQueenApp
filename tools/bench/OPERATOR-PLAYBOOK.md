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

1. **Stop the running AQueen process** (Ctrl-C in its terminal, or kill the `dotnet` PID).
2. **Stop the previous inference server** (llama-server window — Ctrl-C; Ollama can stay up always).
3. **Start the next inference server** per the section below.
4. **Re-export the env vars** AQueen needs and relaunch:
   ```powershell
   dotnet run --project D:\git\AQueenApp\AQueenApp\AQueenApp.csproj --no-launch-profile
   ```
5. **Wait for `Now listening on http://localhost:5000`** then run the bench.

## Batch configs

### B1 — `qwen25coder-ollama` (baseline, Ollama)

Inference server: Ollama already running on `:11434` (no special launch).

```powershell
$env:ModelGateway__Provider = 'ollama'
$env:OllamaSettings__Model  = 'qwen2.5-coder:7b'
$env:ASPNETCORE_URLS        = 'http://localhost:5000'
dotnet run --project D:\git\AQueenApp\AQueenApp\AQueenApp.csproj --no-launch-profile
```

Bench:
```powershell
pwsh -NoProfile -File D:\git\AQueenApp\tools\bench\run-bench.ps1 -Config qwen25coder-ollama -Trials 5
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
$env:ModelGateway__Provider      = 'llamacpp'
$env:LlamaCppSettings__BaseUrl   = 'http://localhost:8080'
$env:LlamaCppSettings__ModelLabel = 'xlam2-spec'
$env:ASPNETCORE_URLS             = 'http://localhost:5000'
dotnet run --project D:\git\AQueenApp\AQueenApp\AQueenApp.csproj --no-launch-profile
```

Bench:
```powershell
pwsh -NoProfile -File D:\git\AQueenApp\tools\bench\run-bench.ps1 -Config xlam2-spec -Trials 5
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
$env:ModelGateway__Provider      = 'llamacpp'
$env:LlamaCppSettings__BaseUrl   = 'http://localhost:8080'
$env:LlamaCppSettings__ModelLabel = 'qwen25coder-bart-spec'
$env:ASPNETCORE_URLS             = 'http://localhost:5000'
dotnet run --project D:\git\AQueenApp\AQueenApp\AQueenApp.csproj --no-launch-profile
```

Bench:
```powershell
pwsh -NoProfile -File D:\git\AQueenApp\tools\bench\run-bench.ps1 -Config qwen25coder-bart-spec -Trials 5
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
$env:ModelGateway__Provider      = 'llamacpp'
$env:LlamaCppSettings__BaseUrl   = 'http://localhost:8080'
$env:LlamaCppSettings__ModelLabel = 'qwen3-8b-spec'
$env:ASPNETCORE_URLS             = 'http://localhost:5000'
dotnet run --project D:\git\AQueenApp\AQueenApp\AQueenApp.csproj --no-launch-profile
```

Bench:
```powershell
pwsh -NoProfile -File D:\git\AQueenApp\tools\bench\run-bench.ps1 -Config qwen3-8b-spec -Trials 5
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
