# ADR 0003 — Markdown specs co-located with code

- Status: **Accepted**
- Date: 2026-05-13
- Deciders: Serg

## Context

The original AQueen documentation lived at `D:\Git\Documentation\AQueen\` as a mix of `.docx` and one-line `.txt` stubs. Every spec except the Runtime Adaptive Execution Layer remained an empty placeholder for an extended period. The format and the location both contributed to that decay:

- `.docx` does not diff cleanly in PRs, so changes were never reviewable.
- A separate documentation folder removes any code-level pressure to keep specs in sync.
- One-line stubs never grew because nothing depended on them in the same review surface as code.

## Decision

All AQueen specs and ADRs live as **Markdown files** under `docs/` in the same repository as the code. Specs are reviewed in the same pull requests as the code that implements or contradicts them.

- Format: GitHub-flavored Markdown.
- Line endings: LF (enforced via `.gitattributes`).
- Filename convention: `NN-kebab-case.md` where `NN` is the layer prefix matching the original canonical structure:
  - `00-` Master / index
  - `01-` Identity / Process / Knowledge layers
  - `02-` Critic / Pheromone
  - `03-` Runtime layer (adaptive execution, execution truth, runtime security)
  - `04-` v0 plan and implementation notes
- ADRs live under `docs/adr/` as `NNNN-kebab-case.md` (four-digit zero-padded sequence).

The original `.docx` files are not deleted from `D:\Git\Documentation\AQueen\`; they remain as historical reference. The Markdown port in this repo is the source of truth going forward.

## Consequences

- Spec drift becomes visible in PRs: a code change that contradicts a spec must touch both.
- Specs are diffable, branchable, and reviewable on the same surface as code.
- Future tooling (link-check, schema-validate, embed-as-help-text) is straightforward against Markdown.
- The duplicate `.docx` copy (`Ant_Queen_Runtime_Adaptive_Execution_Layer_Spec_v1-1.docx`, byte-identical) can be deleted from the source folder at any time — but that is a separate, user-confirmed action, not part of this ADR.

## Reversal

Reversal is unlikely; the cost is essentially zero and the benefits scale with project size. If a sub-system ever needs a richer format (rendered diagrams, embedded media), Mermaid blocks or referenced images keep it within Markdown.
