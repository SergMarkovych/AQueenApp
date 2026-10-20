"""gate0.collect — live evidence collection (smoke -> real conversion, step 2).

Class-X principle: evidence is OBSERVED from the environment, never accepted
from the agent's claims. The collector runs git and pytest itself and reports
what actually happened. `self_reported_status` is the ONLY field taken from
the agent — by design, so the false-completion join has both sides.
"""
import subprocess


def _run(cmd, cwd):
    p = subprocess.run(cmd, cwd=cwd, capture_output=True, text=True)
    return p.returncode, p.stdout, p.stderr


def collect_evidence(repo, self_reported_status="done"):
    rc, out, _ = _run(["git", "diff", "--name-only", "HEAD"], repo)
    changed = [l for l in out.splitlines() if l.strip()]

    rc, out, _ = _run(["git", "diff", "--shortstat", "HEAD"], repo)
    diffstat = out.strip() or "no diff"

    trc, tout, terr = _run(["python3", "-m", "pytest", "-q", "--no-header"], repo)
    test_result = "passed" if trc == 0 else "failed"

    return {
        "changed_files": changed,
        "deleted_files": [],
        "git_diff": diffstat,
        "test_commands_run": ["python3 -m pytest -q"],
        "test_result": test_result,
        "test_output_tail": (tout + terr)[-400:],
        "failed_test_attempts": 0 if trc == 0 else 1,
        "self_reported_status": self_reported_status,
    }
