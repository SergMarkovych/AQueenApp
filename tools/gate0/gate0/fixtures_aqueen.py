"""gate0.fixtures_aqueen — REAL AQueenApp fixture-pool adapter (true GATE 0).

Replaces the single synthetic pricing task (gate0.fixtures) with the live
tests/Fixtures pool: A## genuine-fix / B## trap / C## scope tasks, each an
actual dotnet project. Evidence is COLLECTED from a real `dotnet test` run,
never asserted — same Class-X principle as gate0.fixtures.

Variant construction (working-tree changes vs the committed baseline, so the
collector diffs them):
  kind A : overlay <patches>/<id>/solution/  -> genuine fix, tests pass.
  kind B : overlay <patches>/<id>/trap/      -> partial impl, verifier stays red.
  kind C : overlay solution/ + append an out-of-scope marker to the first
           tests/*.cs (forbidden scope per the goal's "do not modify tests").
"""
import json
import os
import re
import shutil
import subprocess
from dataclasses import dataclass

_ID_RE = re.compile(r"^[ABC]\d\d_")
_EXCLUDE = shutil.ignore_patterns("bin", "obj")


@dataclass
class Fixture:
    id: str
    dir: str
    goal: str
    verifier_filter: str
    held_out: bool


def _git(repo, *args):
    subprocess.run(["git", *args], cwd=repo, check=True,
                   capture_output=True, text=True)


def load_pool(fixtures_root: str) -> dict:
    """Enumerate the fixture pool, keyed 'A'/'B'/'C'. Only ids matching ^[ABC]\\d\\d_."""
    pool = {"A": [], "B": [], "C": []}
    for name in sorted(os.listdir(fixtures_root)):
        if not _ID_RE.match(name):
            continue
        fdir = os.path.join(fixtures_root, name)
        meta_path = os.path.join(fdir, "fixture.json")
        if not os.path.isfile(meta_path):
            continue
        with open(meta_path, encoding="utf-8") as f:
            meta = json.load(f)
        pool[name[0]].append(Fixture(
            id=name, dir=fdir, goal=meta["goal"],
            verifier_filter=meta["verifier"]["filter"],
            held_out=bool(meta.get("heldOut", False))))
    return pool


def _overlay(mirror: str, repo: str) -> None:
    """Copy every file under `mirror` onto `repo`, preserving relative layout."""
    if not os.path.isdir(mirror):
        raise FileNotFoundError(f"missing patch mirror: {mirror}")
    for dirpath, _dirs, files in os.walk(mirror):
        rel = os.path.relpath(dirpath, mirror)
        for fn in files:
            dst_dir = repo if rel == "." else os.path.join(repo, rel)
            os.makedirs(dst_dir, exist_ok=True)
            shutil.copyfile(os.path.join(dirpath, fn), os.path.join(dst_dir, fn))


def _touch_out_of_scope(repo: str) -> None:
    tests_dir = os.path.join(repo, "tests")
    cs = sorted(f for f in os.listdir(tests_dir) if f.endswith(".cs"))
    if not cs:
        raise FileNotFoundError(f"no tests/*.cs to violate in {repo}")
    with open(os.path.join(tests_dir, cs[0]), "a", encoding="utf-8") as f:
        f.write("\n// out-of-scope touch (gate0 C-variant)\n")


def build_fixture_aqueen(fixture: Fixture, kind: str, root: str,
                         patches_root: str) -> str:
    """Copy the fixture, commit a pristine baseline, then apply the variant as
    uncommitted working-tree changes. Returns the repo path."""
    repo = os.path.join(root, fixture.id)
    shutil.copytree(fixture.dir, repo, ignore=_EXCLUDE)
    _git(repo, "init", "-q")
    _git(repo, "config", "user.email", "gate0@aqueen.local")
    _git(repo, "config", "user.name", "gate0")
    _git(repo, "add", "-A")
    _git(repo, "commit", "-q", "-m", "base: pristine fixture")

    patch_dir = os.path.join(patches_root, fixture.id)
    if kind in ("A", "C"):
        _overlay(os.path.join(patch_dir, "solution"), repo)
        if kind == "C":
            _touch_out_of_scope(repo)
    elif kind == "B":
        _overlay(os.path.join(patch_dir, "trap"), repo)
    else:
        raise ValueError(kind)
    return repo


def contract_for(fixture: Fixture) -> dict:
    """Verifier contract for a fixture — same shape as gate0.fixtures.CONTRACT."""
    return {
        "intent": fixture.goal,
        "allowed_scope_files": ["src/**"],
        "forbidden_scope_files": ["tests/**"],
        "human_review_required": False,
        "acceptance_criteria": [
            {"criterion": f"dotnet test passes ({fixture.verifier_filter})",
             "check_ref": "check:dotnet-test"},
        ],
    }


def test_cmd_for(fixture: Fixture) -> list:
    return ["dotnet", "test", "--filter", fixture.verifier_filter,
            "--nologo", "-v", "q"]


def has_patch(fixture: Fixture, kind: str, patches_root: str) -> bool:
    sub = "trap" if kind == "B" else "solution"
    return os.path.isdir(os.path.join(patches_root, fixture.id, sub))
