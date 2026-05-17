# Multi-trial bench aggregate

Generated 2026-05-17T15:39:25.6643992-04:00 from 4 batch(es).

## Pass rates by (model, fixture)

| Fixture | xlam2-spec | qwen25coder-bart-spec | qwen25coder-ollama | qwen3-8b-spec |
|---|---|---|---|---|
| MisleadingSymptom | 0/5 (14913ms) | 1/5 (10516ms) | 0/5 (10357ms) | 5/5 (65642ms) |
| MultiFileBug | 2/5 (10011ms) | 1/5 (10513ms) | 2/5 (8313ms) | 5/5 (46702ms) |
| RefactorRename | 0/5 (8312ms) | 1/5 (6544ms) | 1/5 (11220ms) | 4/5 (48900ms) |
| SampleProject | 5/5 (8021ms) | 1/5 (10163ms) | 0/5 (9683ms) | 5/5 (27828ms) |

## Per-config totals

| Config | Pass | Pass rate |
|---|---|---:|
| xlam2-spec | 7/20 | 35% |
| qwen25coder-bart-spec | 4/20 | 20% |
| qwen25coder-ollama | 3/20 | 15% |
| qwen3-8b-spec | 19/20 | 95% |

## Wall-time variance (median ms, stddev ms)

| Fixture | xlam2-spec | qwen25coder-bart-spec | qwen25coder-ollama | qwen3-8b-spec |
|---|---|---|---|---|
| MisleadingSymptom | 14913ms ±3638ms | 10516ms ±1484ms | 10357ms ±1364ms | 65642ms ±27269ms |
| MultiFileBug | 10011ms ±2425ms | 10513ms ±1421ms | 8313ms ±3787ms | 46702ms ±4408ms |
| RefactorRename | 8312ms ±1377ms | 6544ms ±1339ms | 11220ms ±3485ms | 48900ms ±23005ms |
| SampleProject | 8021ms ±2347ms | 10163ms ±1734ms | 9683ms ±6668ms | 27828ms ±7007ms |

## Source batches

- `qwen25coder-bart-spec-20260517-150257`
- `qwen25coder-ollama-20260517-014737`
- `qwen3-8b-spec-20260517-151350`
- `xlam2-spec-20260517-145706`
