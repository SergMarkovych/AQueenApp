# ADR 0008 — llama.cpp + speculative decoding (evaluated, deferred)

- Status: **Deferred** (measurement done; integration not done)
- Date: 2026-05-16
- Deciders: Serg
- Relates to: [ADR-0007](0007-ollama-as-optional-provider.md)

## Context

The local-model bake-off on the `SampleProject` fixture established
qwen2.5-coder:7b on Ollama as the fastest configuration on the rig (~12.6 s
end-to-end for a 4-step run). The remaining headroom for raw inference speed
lives in two directions:

- A different engine — Ollama is built on top of llama.cpp and adds Go-layer
  overhead. Published benchmarks put llama.cpp ~15-30% ahead of Ollama on
  single-stream throughput and ~20% lower VRAM usage.
- Speculative decoding — a small "draft" model proposes N tokens ahead, the
  target model verifies them in one parallel pass. Up to ~2× throughput with
  zero quality loss when the draft and target agree.

Ollama 0.23.3 (the version on this rig) does not have speculative decoding
exposed; PR #8134 lands it under a `OLLAMA_SPECULATIVE_DECODE` env var in
0.24+. llama.cpp has had speculative decoding for many releases and exposes
it directly via `--spec-draft-model` / `--spec-draft-n-max` etc.

## Phase A — measurement (done)

Ran `llama-server` (b9174, CUDA 13.1 build, RTX 5070 Ti) against a code-gen
prompt and an AQueen-shaped agent prompt, with one target + one same-family
draft model, full GPU offload. Compared to Ollama serving the same model.

### Code-gen prompt — "write quicksort + 3 tests"

| Engine | Model | Wall | Tokens | tok/s | Speedup |
|---|---|---:|---:|---:|---:|
| Ollama | qwen2.5-coder:7b | 13.8 s | 516 | **55.1** | 1.0× |
| llama.cpp + spec | qwen2.5-coder:7b + 0.5b draft | 5.0 s | 458 | **163.5** | **2.97×** |

Draft acceptance on the code-gen prompt: **98.2%** — near-perfect; the 0.5B
draft predicts almost exactly what the 7B target would produce.

### AQueen-shaped prompt — system + observation + 4 tools

| Engine | Model | Wall | tok/s | Tool call shape |
|---|---|---:|---:|---|
| Ollama | qwen3:8b | 26.3 s | 23.9 | structured ✓ |
| llama.cpp + spec | Qwen3-8B + Qwen3-0.6B draft | **5.14 s** | **83.1** | structured ✓ |

**5.1× speedup** on the agent prompt. Tool call comes back as
`tool_calls[0].function.name = list_files` with arguments parsed cleanly.
Draft acceptance dropped to **73.4%** (fewer code-like patterns to predict;
still meaningful).

### Critical caveat — qwen2.5-coder under llama.cpp is broken for tools

Running qwen2.5-coder:7b through llama-server's OpenAI tool layer produces
malformed output:

```
{{"name": "list_files", "arguments": {"path": "."}}}
```

with literal **double braces**, regardless of the `--jinja` flag, regardless
of `tool_choice: "required"`. The chat template loaded was plain ChatML
(`<|im_start|>system...`) with no tool-call extension recognized for the
Coder split. **Qwen3-8B does not have this problem** — its tools land in
structured `tool_calls[]`.

The integration path therefore must use **Qwen3-8B as the llama.cpp model,
not Qwen2.5-Coder.** Qwen2.5-Coder remains the fastest option on Ollama.

## Decision

**Defer the integration.** The speed gain (~5× on agent prompts) is real
and motivated, but Phase B requires:

1. `LlamaCppModelGateway` — talks to `/v1/chat/completions`; maps the OpenAI
   response shape (`choices[].message`, `usage.prompt_tokens/completion_tokens`)
   onto AQueen's `ModelResponse`.
2. A third `ModelGateway:Provider` value (`llamacpp`) and corresponding DI
   wiring in `EngineExtensions.cs:27-43`.
3. `LlamaCppSettings` (base URL, target model path or HF reference, draft
   model path, spec-decode flags, GPU layer counts). Most of these belong to
   `llama-server`'s startup flags, not the gateway, but the gateway must know
   where llama-server is listening.
4. A health check for llama-server's `/health` endpoint at startup, parallel
   to what ADR-0007 says about the Ollama health probe.
5. Tests for the new gateway (mirror the OllamaModelGatewayMapResponseTests
   shape).

Realistic effort: 3-5 hours focused engineering. The owner chose to capture
the measurement findings now and decide on the implementation in a separate
session.

## Operational notes for a future Phase B

- Server invocation that works on this rig (use as the baseline command):
  ```
  llama-server.exe ^
    -m  D:\tools\llama.cpp\models\Qwen3-8B-Q4_K_M.gguf ^
    --spec-draft-model D:\tools\llama.cpp\models\Qwen3-0.6B-Q8_0.gguf ^
    -ngl 999 -ngld 999 ^
    --spec-draft-n-max 16 ^
    --port 8080 ^
    -c 8192
  ```
  Do **not** pass `--jinja`. It is not the cause of the qwen2.5-coder tool
  template bug, but it adds complexity without benefit for Qwen3.

- llama-server's HF auto-download (`-hf`/`--hf-repo`) fails on Windows with
  SSL verification errors. Download GGUFs by hand from HuggingFace and pass
  via `-m`/`--spec-draft-model`.

- The OpenAI tool-call layer is reliable for Qwen3-8B. It is **not** reliable
  for Qwen2.5-Coder (any size). If the chosen target ever becomes a coder
  split, expect to add a `{{...}}`-stripping content fallback paralleling
  the one already in `OllamaModelGateway.MapResponseContent`.

- Ollama remains the model store. llama.cpp doesn't have a managed library;
  GGUFs live at user-controlled paths. Don't delete Ollama after a Phase B
  integration — the existing four kept models (`qwen2.5-coder:7b`, `qwen3:8b`,
  `qwen2.5-coder:14b`, `qwen3-vl:8b`) still serve the Ollama provider.

## Consequences

- Adds a third provider when implemented. ADR-0007's "the active provider is
  selected by configuration" extends to three values; the gateway-selection
  block in `EngineExtensions.cs` grows one branch.
- Ollama and llama.cpp providers can coexist on the same machine on different
  ports (11434 vs 8080).
- The deferred status of this ADR is itself the decision: the integration is
  the right move *eventually*; the measurement says ~5× speed and we know
  exactly how to get it, but tonight's work is bug-fix-shaped, not
  feature-add-shaped.

## Reversal

Deletion of `D:\tools\llama.cpp\` (binaries + GGUFs, ~10 GB) reverts the
local install. AQueen has no dependency on llama.cpp until Phase B lands;
keeping the binaries on disk costs nothing.

## Addendum — re-evaluation of previously-dead-end models under llama.cpp

After the main Phase A measurement, three models previously dropped from the
Ollama bake-off were retested under llama.cpp to see if the engine swap
changes the outcome. All AQueen-shaped probes, same prompt structure.

| Model | Was dropped because | Result under llama.cpp |
|---|---|---|
| Devstral 24B | Ollama OOM (29.7 GiB est.) | **Works.** 2.76 s, 43.4 tps, clean `tool_calls[]`. Engine swap unblocks. |
| Qwen3-Coder-30B-A3B (MoE) | Slower than 7B on Ollama | **Still dead.** 12.88 s, 9.1 tps. 17 GB > 16 GB VRAM forces CPU spill; MoE's 3.3B-active-params advantage is negated by RAM-access latency. |
| xLAM-2 8B (BFCL #1) | Not packaged on Ollama | **Fastest of all tested.** 2.47 s, 120.8 tps. Tool call lands as JSON array inside `content` (`[{"name":...,"arguments":{...}}]`), not in structured `tool_calls[]` — needs a small content fallback (~5 lines, paralleling the existing Ollama one). |

### Updated implications for a future Phase B

- **xLAM-2 8B is the strongest candidate** on this hardware: BFCL #1 tool-use
  pedigree + 120 tps + 5 GB on disk. The integration cost is a content-array
  fallback in `LlamaCppModelGateway.MapResponseContent` (parse `[{...}]`,
  pick first element, synthesize `ToolUseBlock`).
- **Devstral 24B** is the strongest fallback if xLAM-2 quality disappoints on
  harder fixtures. Clean structured tool calls; no fallback needed.
- **Qwen3-Coder-30B-A3B** is not worth the disk (17 GB) on a 16 GB-VRAM rig.
  Useful only with more VRAM, where MoE's compute advantage isn't eaten by
  CPU spill.

The ranking on this hardware (lower wall time = better):

```
xLAM-2 8B (llama.cpp)        2.47 s   — needs array-in-content fallback
Devstral 24B (llama.cpp)     2.76 s   — clean tool_calls[]
qwen2.5-coder:7b (Ollama)    3.15 s/step (full-run avg)
Qwen3-8B + spec (llama.cpp)  5.14 s   — thinking-mode overhead
qwen3:8b (Ollama)           26.30 s   — thinking-mode + Ollama overhead
Qwen3-Coder-30B-A3B (llama.cpp)  12.88 s — partial spill
```

The deferral decision stands: capture the measurement, integrate later. The
Phase B implementation now has **two viable target models** (xLAM-2 + Devstral)
both ~3-5× faster than the current Ollama winner, with different tool-call
shapes that imply slightly different fallback parsers.
