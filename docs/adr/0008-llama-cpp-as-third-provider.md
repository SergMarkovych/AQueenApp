# ADR 0008 — llama.cpp + speculative decoding (integrated)

- Status: **Accepted** (gateway built; in-vivo verified with Qwen3-8B)
- Date: 2026-05-16 / Phase B: 2026-05-17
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

**Integrate as a third `ModelGateway:Provider` (`llamacpp`).** llama-server's
configuration — model selection, speculative decoding, GPU layer counts —
stays at the server's startup flags; the gateway just needs to know where it
listens.

### What landed in Phase B

1. **`LlamaCppModelGateway`** (`AQueenApp/Engine/ModelGateway/`) — talks to
   `/v1/chat/completions`; maps the OpenAI response shape (`choices[].message`,
   `usage.prompt_tokens / completion_tokens`) onto AQueen's `ModelResponse`.
   Handles the spec quirk that `tool_calls[].function.arguments` is a
   JSON-encoded STRING (must be parsed back to `JsonElement`).
2. **`LlamaCppSettings`** (`AQueenTypes/Types/Configurations/OllamaSettings.cs`,
   alongside the others) — `BaseUrl` (default `http://localhost:8080`) and
   `ModelLabel` (informational, written into `ModelCallAuditRow.ModelId`).
3. **DI wiring** — `EngineExtensions.cs` gets a third branch when
   `ModelGateway:Provider = "llamacpp"`. Configuration binding added in
   `ConfigurationExtensions.cs`. Default `appsettings.json` carries an
   inert `LlamaCppSettings` section so the binding is always present.
4. **Three-shape content fallback** in `MapResponseContent` — covers the
   formats observed in Phase A:
   - `[{"name":..., "arguments":{...}}]` — JSON array (xLAM-2)
   - `{"name":..., "arguments":{...}}` — bare object (qwen-coder Ollama-shape)
   - `{{"name":..., "arguments":{...}}}` — double-braced (qwen-coder llama.cpp
     Jinja artefact)
5. **11 unit tests** in `LlamaCppModelGatewayMapResponseTests`. Cover the
   structured tool-call path with JSON-string arguments, all three content
   shapes, code-fence wrappers, preamble-then-payload, parameters-vs-arguments
   alias, no-duplication when tool_calls[] already present, empty choices.

Full test suite: **150/150 pass.**

### In-vivo verification (2026-05-17)

Configuration:
- `llama-server` with `Qwen3-8B-Q4_K_M.gguf` + `Qwen3-0.6B-Q8_0.gguf` as draft,
  `--spec-draft-n-max 16`, full GPU offload, port 8080.
- `AQueenApp` with env `ModelGateway__Provider=llamacpp`,
  `LlamaCppSettings__BaseUrl=http://localhost:8080`.
- Fixture: clean `SampleProject` staged at
  `tests/Fixtures/.aqueen-runs/qwen3-llamacpp/SampleProject`.

Run `01KRSZSA4RDB0WTVV1JK7X5XFF` (Qwen3-8B + spec):
- **succeeded** in 4 steps, 26.3 s wall, 6,206 in / 1,633 out tokens
- Critic verdict: **pass** (cited the post-edit-tests verification rule)
- Mechanical criteria both pass

### The real apples-to-apples win — bartowski qwen2.5-coder-7b

The Qwen3-8B run above is not a fair engine A/B vs Ollama's qwen2.5-coder:7b
default (different model, different generation rate). The fair comparison
needs the **same model** on both engines. That's `qwen2.5-coder:7b`.

Official `Qwen/Qwen2.5-Coder-7B-Instruct-GGUF` ships a broken Jinja chat
template under llama-server (emits literal `{{name:..., arguments:...}}`).
**`bartowski/Qwen2.5-Coder-7B-Instruct-GGUF`** is the community re-quant with
a patched template — and with the proper flags (`--jinja -fa` per the
official llama.cpp docs) it works correctly.

Run `01KRT17M9VZRAGVBCN8VMCRNVG` (bartowski qwen2.5-coder + 0.5B draft + spec):
- **succeeded** in 3 steps, 9.6 s wall, 4,783 in / 402 out tokens
- Critic verdict: **pass** with clean note
- The new content fallback caught the code-fenced JSON object emitted by
  the model (`{"name":..., "arguments":...}` inside ` ```json ` ... ` ``` `).

This is the **engine swap actually winning end-to-end on the same model
family**. Compared to Ollama qwen2.5-coder:7b (12.6 s): **24% faster wall
time, one fewer step.**

### What this does and does not buy

| Engine | Model | Fixture wall | Steps | Notes |
|---|---|---:|---:|---|
| **llamacpp** | **bartowski qwen2.5-coder-7b + spec** | **9.6 s** | 3 | new fastest path |
| Ollama | qwen2.5-coder:7b | 12.6 s | 4 | previous fastest |
| llamacpp | Qwen3-8B + spec | 26.3 s | 4 | thinking-mode tokens |
| Ollama | qwen3:8b | 30-50 s | 4 | same model, no spec, no engine gain |

The 5× token-throughput gain from Phase A still doesn't translate to 5×
wall time on this trivial fixture (4 steps generate so few tokens each that
tool-dispatch + verification overhead dominate). But the **24% end-to-end
win is real and reproducible** with the right GGUF source.

### Operational notes for using bartowski qwen2.5-coder

```
llama-server.exe ^
  -m  D:\tools\llama.cpp\models\qwen2.5-coder-7b-bartowski-q4km.gguf ^
  --spec-draft-model D:\tools\llama.cpp\models\qwen2.5-coder-0.5b-instruct-q8_0.gguf ^
  -ngl 999 -ngld 999 ^
  --spec-draft-n-max 16 ^
  --jinja -fa on ^
  --port 8080 ^
  -c 8192
```

The `--jinja` flag is **required** for tool-call template rendering. The
`-fa on` flag enables flash attention. With these flags the GGUF-embedded
template produces code-fenced JSON in `content`; the LlamaCppModelGateway's
`TryParseInlineToolCall` strips the fence and synthesizes a `ToolUseBlock`.

The official `Qwen/Qwen2.5-Coder-7B-Instruct-GGUF` does NOT work with these
flags — it emits literal `{{...}}` braces from its broken Jinja template.
Always pull `bartowski/` for community-patched Qwen2.5-Coder templates.

The new gateway **does not** win on the Calculator.Add fixture. It's about 2×
slower than the current Ollama default. The 5× token-throughput gain measured
in Phase A only pays off when output tokens dominate — long reasoning chains,
code generation, multi-file edits. For decisive 4-step tool-call trajectories
on a trivial bug, prompt eval + tool dispatch dominate; per-token speed is
not the bottleneck.

**Position the new provider for harder fixtures**, not as the default for
demos. Keep `Provider=ollama` + `qwen2.5-coder:7b` for the fast path; switch
to `Provider=llamacpp` when reasoning quality matters more than wall time.

### xLAM-2 — fixed with a custom Jinja override

The GGUF-embedded chat template uses `dict(message.items() | rejectattr(...))`
which llama.cpp's MiniJa parser rejects (`selectattr: item is not an object`).
Custom Jinja written from xLAM-2's documented Llama-3-format prompt
(`docs/templates-xlam2.jinja`) sidesteps the unsupported filter entirely.

Caveats discovered while writing it:
- llama-server runs `common_chat_verify_template` at startup with a sample
  tool-call message; missing `arguments` in the rendered output fails JSON
  validation. Fixed by `arguments | default('{}', true)` in the assistant
  branch.
- The template emits tool calls as a literal JSON array
  `[{"name":..., "arguments":{...}}]` in plain `content` (the format xLAM-2
  was trained on). llama-server's auto-parser doesn't recognise it, so
  `message.tool_calls[]` stays empty — but `LlamaCppModelGateway`'s
  array-shape content fallback (already in place from Phase B) catches it.

Run `01KRT2A0QVJH364P2ZGJAEAX76` (xLAM-2 + custom Jinja, no spec decoding):
- **succeeded in 3 steps, 9.27 s, 4,283 in / 240 out tokens**
- Critic verdict: pass
- **Fastest end-to-end of all configurations tested.** Beats bartowski
  qwen2.5-coder-7b at 9.6 s, beats Ollama qwen2.5-coder:7b at 12.6 s
  (26% faster), beats yesterday's qwen3-vl:8b baseline by 18.4×.

Launch command (no spec decoding):
```
llama-server.exe ^
  -m  D:\tools\llama.cpp\models\Llama-xLAM-2-8B-fc-r-Q4_K_M.gguf ^
  -ngl 999 --jinja --chat-template-file D:\tools\llama.cpp\templates\xlam2.jinja ^
  -fa on --port 8080 -c 8192
```

The repository carries a copy at `docs/templates-xlam2.jinja` for future
reference.

### xLAM-2 + Llama-3.2-1B draft for spec decoding

Same family (Llama-3.x) so tokenizers match and the draft model can sit in
front of xLAM-2's verification pipeline. Pulled
`bartowski/Llama-3.2-1B-Instruct-GGUF:Q8_0` (1.23 GB) and ran with
`--spec-draft-model`. Run `01KRT40CS6BWF7VQHFVWPXXKAT`:

| | Wall | Steps | Tokens in / out |
|---|---:|---:|---|
| xLAM-2 + spec | 8.84 s | 3 | 4,283 / 253 |
| xLAM-2 (no spec) | 9.27 s | 3 | 4,283 / 240 |

**~5% gain.** Modest because xLAM-2's tool-call outputs are decisive (~20-25
tokens per step) — spec decoding's per-step overhead eats most of the
savings on short generations. Draft acceptance on a direct probe: 79.2%
(19 of 24 tokens accepted). The gain would compound on longer-output
workloads (Critic narration, multi-paragraph reasoning, code-gen). Worth
keeping pairing config since the 1B draft is only 1.23 GB and never hurts.

Launch command with spec:
```
llama-server.exe ^
  -m  D:\tools\llama.cpp\models\Llama-xLAM-2-8B-fc-r-Q4_K_M.gguf ^
  --spec-draft-model D:\tools\llama.cpp\models\Llama-3.2-1B-Instruct-Q8_0.gguf ^
  -ngl 999 -ngld 999 --spec-draft-n-max 16 ^
  --jinja --chat-template-file D:\tools\llama.cpp\templates\xlam2.jinja ^
  -fa on --port 8080 -c 8192
```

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
