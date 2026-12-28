"""Fail-closed release gate: execute the real previous release and candidate."""
from pathlib import Path
import shutil
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
PROBE = Path("tests/PCasa.SchemaUpgradeProbe")


def run(*args, cwd=ROOT, capture=False):
    return subprocess.run(
        list(map(str, args)), cwd=cwd, check=True, text=True,
        stdout=subprocess.PIPE if capture else None,
    ).stdout


def main():
    # The first-parent history is the immutable main release lineage.
    # Excluding HEAD also handles reruns of an already tagged candidate.
    tag = run("git", "describe", "--first-parent", "--tags", "--abbrev=0",
              "--match", "v[0-9]*", "HEAD^", capture=True).strip()
    if not tag:
        raise RuntimeError("No previous PCasa release tag; refusing to bypass schema gate.")
    print(f"Testing actual predecessor {tag}", flush=True)
    with tempfile.TemporaryDirectory(prefix="pcasa-schema-gate-") as temp:
        temp = Path(temp)
        previous = temp / "previous"
        fixture = temp / "released.db"
        run("git", "worktree", "add", "--detach", previous, tag)
        try:
            # Published releases from Alpha.255 already contain the harness.
            # Replace only the test harness in the disposable previous tree;
            # the released production assemblies remain untouched.
            if (previous / PROBE).exists():
                shutil.rmtree(previous / PROBE)
            shutil.copytree(ROOT / PROBE, previous / PROBE,
                            ignore=shutil.ignore_patterns("bin", "obj"))
            run("dotnet", "run", "--project", previous / PROBE,
                "--configuration", "Release", "--", "create", fixture, cwd=previous)
            run("dotnet", "run", "--project", ROOT / PROBE,
                "--configuration", "Release", "--", "verify", fixture)
        finally:
            run("git", "worktree", "remove", "--force", previous)


if __name__ == "__main__":
    main()
