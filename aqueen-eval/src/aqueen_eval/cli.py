"""argparse-driven CLI for `aqueen-eval`."""

from __future__ import annotations

import argparse
import sys
from pathlib import Path

from aqueen_eval.analyzer import summarize
from aqueen_eval.gold_validator import load_stats, render_text
from aqueen_eval.loader import Run, RunMeta, build_run_meta_map, load_runs
from aqueen_eval.report import render_markdown
from aqueen_eval.run_labeller import build_report, write_report
from aqueen_eval.run_to_gold import mine, write_jsonl

# Below this many real runs, a mined gold set is too small to scale anything;
# the CLI warns and stays data-blocked rather than pretending it succeeded.
_MIN_RUNS_TO_SCALE = 10


def _resolve_results_paths(raw: list[str] | None) -> list[Path]:
    """Map each --bench-results argument to a `results.jsonl` file.

    A directory argument is resolved to `results.jsonl` inside it; a file
    argument is used as-is. Non-existent paths are dropped silently so a stale
    argument never aborts the summary (`build_run_class_map` then simply yields a
    smaller / empty map and behaviour falls back to the unmapped path)."""
    out: list[Path] = []
    for item in raw or []:
        p = Path(item)
        candidate = p / "results.jsonl" if p.is_dir() else p
        if candidate.is_file():
            out.append(candidate)
    return out


def _split_arms(
    runs: list[Run], meta_map: dict[str, RunMeta]
) -> tuple[list[Run], list[Run]]:
    """Split loaded runs into (governed, baseline) by `runMode` from the meta
    map. APrime rows are the ungoverned baseline; "Governed" and any
    empty/legacy run (no meta, or blank runMode) fall into the governed arm."""
    governed: list[Run] = []
    baseline: list[Run] = []
    for r in runs:
        meta = meta_map.get(r.run_id)
        if meta is not None and meta.run_mode == "APrime":
            baseline.append(r)
        else:
            governed.append(r)
    return governed, baseline


def _cmd_summary(args: argparse.Namespace) -> int:
    runs_root = Path(args.runs_dir).resolve()
    runs = load_runs(runs_root)
    meta_map = build_run_meta_map(_resolve_results_paths(args.bench_results))
    if meta_map:
        governed, baseline = _split_arms(runs, meta_map)
        summary = summarize(governed, meta_map=meta_map, baseline_runs=baseline)
    else:
        summary = summarize(runs)
    report = render_markdown(summary, runs_dir=str(runs_root))
    if args.out:
        out_path = Path(args.out)
        out_path.write_text(report, encoding="utf-8")
        print(f"Wrote {out_path} ({len(runs)} run(s)).", file=sys.stderr)
    else:
        sys.stdout.write(report)
    return 0


def _cmd_goldstats(args: argparse.Namespace) -> int:
    report_path = Path(args.report).resolve()
    stats = load_stats(report_path)
    text = render_text(stats)
    if args.out:
        out_path = Path(args.out)
        out_path.write_text(text, encoding="utf-8")
        print(f"Wrote {out_path}.", file=sys.stderr)
    else:
        sys.stdout.write(text)
    return 0 if stats.gate_meaningful else 2


def _cmd_run_to_gold(args: argparse.Namespace) -> int:
    runs_root = Path(args.runs_root).resolve()
    cases = mine(runs_root)
    out_path = Path(args.out)
    write_jsonl(cases, out_path)
    print(f"Mined {len(cases)} gold case(s) from {runs_root} -> {out_path}.")
    if len(cases) < _MIN_RUNS_TO_SCALE:
        print(
            f"WARNING: only {len(cases)} mined case(s) (< {_MIN_RUNS_TO_SCALE}); "
            "this is too small to scale the Critic gold set. Data-blocked: "
            "fewer than 10 runs carried a Critic verdict.",
            file=sys.stderr,
        )
    return 0


def _cmd_run_label(args: argparse.Namespace) -> int:
    runs_root = Path(args.runs_root).resolve()
    runs = load_runs(runs_root)
    report = build_report(runs, args.model, sample_n=args.sample, base_url=args.base_url)
    out_path = Path(args.out)
    write_report(report, out_path)
    summary = report["summary"]
    print(f"Total runs loaded: {len(runs)}")
    print(f"Cases (with critic_verdict): {summary['total']}")
    print(f"Labelled (llm-judge): {summary['labelled']}")
    print(f"Abstained (seed-only): {summary['abstained']}")
    print(f"Wrote {out_path}.")
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="aqueen-eval",
        description="Offline analysis of AQueen run trees.",
    )
    sub = parser.add_subparsers(dest="command", required=True)

    sp = sub.add_parser("summary", help="Aggregate stats across run trees.")
    sp.add_argument(
        "runs_dir",
        nargs="?",
        default="runs",
        help="Path to a directory containing run subdirectories (default: ./runs).",
    )
    sp.add_argument(
        "-o", "--out",
        default=None,
        help="Write markdown to this file instead of stdout.",
    )
    sp.add_argument(
        "--bench-results",
        nargs="+",
        default=None,
        metavar="PATH",
        help=(
            "One or more bench results.jsonl files (or batch dirs containing "
            "results.jsonl). Joins runId -> task class (A/B/C/misc) AND the verifier "
            "falsePass + runMode signals, so the overhead-ratio groups real runtime "
            "runs by task class and computes baseline-relative benefit (governed vs "
            "the APrime arm). Pass both arms' results to populate it. Omit for "
            "today's proxy-benefit behaviour."
        ),
    )
    sp.set_defaults(func=_cmd_summary)

    gs = sub.add_parser(
        "gold-stats",
        help="Wilson 95% CI analysis of a critic gold-set validation report.",
    )
    gs.add_argument(
        "report",
        help="Path to a critic-gold-validation-<utc>.json report.",
    )
    gs.add_argument(
        "-o", "--out",
        default=None,
        help="Write the text report to this file instead of stdout.",
    )
    gs.set_defaults(func=_cmd_goldstats)

    rg = sub.add_parser(
        "run-to-gold",
        help="Mine real run-trees into Critic gold-set cases (JSONL).",
    )
    rg.add_argument(
        "--runs-root",
        required=True,
        help="Path to a directory containing run subdirectories.",
    )
    rg.add_argument(
        "--out",
        required=True,
        help="Path to write the mined gold-set JSONL.",
    )
    rg.set_defaults(func=_cmd_run_to_gold)

    rl = sub.add_parser(
        "run-label",
        help="Label real run-trees with an LLM judge into a kappa-ready report.",
    )
    rl.add_argument(
        "--runs-root",
        required=True,
        help="Path to a directory containing run subdirectories.",
    )
    rl.add_argument(
        "--model",
        default="qwen2.5:14b",
        help="Ollama model id for the LLM judge (default: qwen2.5:14b).",
    )
    rl.add_argument(
        "--sample",
        type=int,
        default=None,
        help="Label only the first N runs (default: all).",
    )
    rl.add_argument(
        "--base-url",
        default="http://localhost:11434",
        help="Ollama base URL (default: http://localhost:11434).",
    )
    rl.add_argument(
        "--out",
        required=True,
        help="Path to write the kappa-ready JSON report.",
    )
    rl.set_defaults(func=_cmd_run_label)

    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    return args.func(args)


if __name__ == "__main__":
    raise SystemExit(main())
