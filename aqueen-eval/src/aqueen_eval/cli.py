"""argparse-driven CLI for `aqueen-eval`."""

from __future__ import annotations

import argparse
import sys
from pathlib import Path

from aqueen_eval.analyzer import summarize
from aqueen_eval.loader import load_runs
from aqueen_eval.report import render_markdown


def _cmd_summary(args: argparse.Namespace) -> int:
    runs_root = Path(args.runs_dir).resolve()
    runs = load_runs(runs_root)
    report = render_markdown(summarize(runs), runs_dir=str(runs_root))
    if args.out:
        out_path = Path(args.out)
        out_path.write_text(report, encoding="utf-8")
        print(f"Wrote {out_path} ({len(runs)} run(s)).", file=sys.stderr)
    else:
        sys.stdout.write(report)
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
    sp.set_defaults(func=_cmd_summary)

    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    return args.func(args)


if __name__ == "__main__":
    raise SystemExit(main())
