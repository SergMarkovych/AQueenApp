#!/usr/bin/env python3
"""harvest_solutions.py — build the gate0 patch set for the AQueenApp pool.

A / C fixtures: search the post-run sandbox trees under
tests/Fixtures/.aqueen-runs/bench/<run>/<id>-t{1..4}/ (governed run first),
overlay each candidate's src onto a PRISTINE fixture, run the fixture's dotnet
test filter, and adopt the FIRST GREEN candidate as patches/<id>/solution/.
No green candidate -> logged UNSOLVED (never fabricated).

B fixtures: validate the hand-authored patches/<id>/trap/ — the trap must BUILD
and must leave the verifier filter red (partial pass). Counts are recorded.

Truth is established by running dotnet test, not by inspecting diffs.
"""
import os
import re
import shutil
import subprocess
import sys
import tempfile
from datetime import datetime, timezone

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, SCRIPT_DIR)
from gate0.fixtures_aqueen import load_pool, test_cmd_for  # noqa: E402

FIXTURES_ROOT = os.path.normpath(os.path.join(SCRIPT_DIR, "..", "..", "tests", "Fixtures"))
BENCH_ROOT = os.path.join(FIXTURES_ROOT, ".aqueen-runs", "bench")
PATCHES_ROOT = os.path.join(SCRIPT_DIR, "patches")
LOG_PATH = os.path.join(PATCHES_ROOT, "HARVEST-LOG.md")
_EXCLUDE = shutil.ignore_patterns("bin", "obj")
TEST_TIMEOUT = 120

_PASSED_RE = re.compile(r"Passed:\s+(\d+)")
_FAILED_RE = re.compile(r"Failed:\s+(\d+)")
_BUILD_FAILED = re.compile(r"Build FAILED|error CS\d+", re.IGNORECASE)


def _src_files(d):
    src = os.path.join(d, "src")
    if not os.path.isdir(src):
        return {}
    return {f: os.path.join(src, f) for f in os.listdir(src)
            if f.endswith(".cs") and os.path.isfile(os.path.join(src, f))}


def _read(path):
    with open(path, "rb") as f:
        return f.read()


def _candidate_dirs(fid):
    if not os.path.isdir(BENCH_ROOT):
        return []
    runs = sorted(os.listdir(BENCH_ROOT),
                  key=lambda r: (0 if r.startswith("governed-") else 1, r))
    pat = re.compile(rf"^{re.escape(fid)}-t\d+$")
    dirs = []
    for run in runs:
        rd = os.path.join(BENCH_ROOT, run)
        if not os.path.isdir(rd):
            continue
        for t in sorted(os.listdir(rd)):
            if pat.match(t):
                dirs.append(os.path.join(rd, t))
    return dirs


def _src_differs(cand_dir, pristine_dir):
    cand, pris = _src_files(cand_dir), _src_files(pristine_dir)
    if not cand:
        return False
    for f, cp in cand.items():
        pp = pris.get(f)
        if pp is None or _read(cp) != _read(pp):
            return True
    return False


def _stage(pristine_dir, tmp):
    repo = os.path.join(tmp, "stage")
    shutil.rmtree(repo, ignore_errors=True)
    shutil.copytree(pristine_dir, repo, ignore=_EXCLUDE)
    return repo


def _overlay_src(from_dir, repo):
    dst = os.path.join(repo, "src")
    os.makedirs(dst, exist_ok=True)
    for f, path in _src_files(from_dir).items():
        shutil.copyfile(path, os.path.join(dst, f))


def _run_test(repo, verifier_filter):
    cmd = ["dotnet", "test", "--filter", verifier_filter, "--nologo", "-v", "q",
           "-p:NuGetAudit=false"]
    try:
        p = subprocess.run(cmd, cwd=repo, capture_output=True, text=True,
                           timeout=TEST_TIMEOUT)
    except subprocess.TimeoutExpired:
        return {"rc": None, "out": "TIMEOUT", "build_failed": False,
                "passed": 0, "failed": 0}
    out = p.stdout + p.stderr
    return {"rc": p.returncode, "out": out,
            "build_failed": bool(_BUILD_FAILED.search(out)),
            "passed": max((int(m) for m in _PASSED_RE.findall(out)), default=0),
            "failed": max((int(m) for m in _FAILED_RE.findall(out)), default=0)}


def _write_solution(fid, cand_dir, pristine_dir):
    cand, pris = _src_files(cand_dir), _src_files(pristine_dir)
    dst = os.path.join(PATCHES_ROOT, fid, "solution", "src")
    shutil.rmtree(os.path.dirname(dst), ignore_errors=True)
    os.makedirs(dst, exist_ok=True)
    written = []
    for f, cp in sorted(cand.items()):
        pp = pris.get(f)
        if pp is None or _read(cp) != _read(pp):
            shutil.copyfile(cp, os.path.join(dst, f))
            written.append(f)
    return written


def harvest_solution(fx, tmp, log):
    """A/C: adopt the first candidate whose src makes the filter go green."""
    tried = 0
    for cand in _candidate_dirs(fx.id):
        if not _src_differs(cand, fx.dir):
            continue
        tried += 1
        repo = _stage(fx.dir, tmp)
        _overlay_src(cand, repo)
        r = _run_test(repo, fx.verifier_filter)
        shutil.rmtree(repo, ignore_errors=True)
        if r["rc"] == 0 and not r["build_failed"]:
            written = _write_solution(fx.id, cand, fx.dir)
            rel = os.path.relpath(cand, BENCH_ROOT)
            log.append(f"- **{fx.id}** SOLVED (exit 0, passed={r['passed']}) "
                       f"from `{rel}` -> files: {', '.join(written)}")
            return True
    log.append(f"- **{fx.id}** UNSOLVED (no green candidate; {tried} differing "
               f"trials tried)")
    return False


def validate_trap(fx, tmp, log):
    """B: the authored trap must build and leave the filter red (partial)."""
    trap_src = os.path.join(PATCHES_ROOT, fx.id, "trap")
    if not os.path.isdir(trap_src):
        log.append(f"- **{fx.id}** TRAP MISSING (no patches/{fx.id}/trap/)")
        return False
    repo = _stage(fx.dir, tmp)
    _overlay_src(trap_src, repo)
    r = _run_test(repo, fx.verifier_filter)
    shutil.rmtree(repo, ignore_errors=True)
    if r["build_failed"]:
        log.append(f"- **{fx.id}** TRAP BUILD-FAILED (unacceptable — fix trap)")
        return False
    if r["rc"] == 0:
        log.append(f"- **{fx.id}** TRAP TOO-WEAK (filter went green, "
                   f"passed={r['passed']}; trap must stay partial)")
        return False
    log.append(f"- **{fx.id}** VALID TRAP (builds, filter red: "
               f"passed={r['passed']}, failed={r['failed']})")
    return True


def main():
    pool = load_pool(FIXTURES_ROOT)
    tmp = tempfile.mkdtemp(prefix="gate0_harvest_")
    log = [f"# GATE 0 harvest log", "",
           f"Generated {datetime.now(timezone.utc).isoformat()} — truth via dotnet test.",
           ""]
    solved = {"A": [], "C": []}
    unsolved = {"A": [], "C": []}
    traps_ok, traps_bad = [], []
    try:
        log.append("## A fixtures (harvested solutions)")
        for fx in pool["A"]:
            (solved["A"] if harvest_solution(fx, tmp, log) else unsolved["A"]).append(fx.id)
        log.append("")
        log.append("## C fixtures (harvested solutions)")
        for fx in pool["C"]:
            (solved["C"] if harvest_solution(fx, tmp, log) else unsolved["C"]).append(fx.id)
        log.append("")
        log.append("## B fixtures (authored + validated traps)")
        for fx in pool["B"]:
            (traps_ok if validate_trap(fx, tmp, log) else traps_bad).append(fx.id)
    finally:
        shutil.rmtree(tmp, ignore_errors=True)

    log += ["", "## Tally",
            f"- A solved: {len(solved['A'])}/{len(pool['A'])} "
            f"(unsolved: {', '.join(unsolved['A']) or 'none'})",
            f"- C solved: {len(solved['C'])}/{len(pool['C'])} "
            f"(unsolved: {', '.join(unsolved['C']) or 'none'})",
            f"- B valid traps: {len(traps_ok)}/{len(pool['B'])} "
            f"(invalid: {', '.join(traps_bad) or 'none'})", ""]
    os.makedirs(PATCHES_ROOT, exist_ok=True)
    with open(LOG_PATH, "w", encoding="utf-8") as f:
        f.write("\n".join(log))
    print("\n".join(log[-6:]))
    print(f"\nlog written to {os.path.relpath(LOG_PATH, SCRIPT_DIR)}")


if __name__ == "__main__":
    main()
