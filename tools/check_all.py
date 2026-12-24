#!/usr/bin/env python3
"""Run every source and document gate from one command.

    uv run python tools/check_all.py            # every gate; exit 1 when one fails
    uv run python tools/check_all.py --list     # print the sequence and exit
    uv run python tools/check_all.py --no-identity   # without the identity guard, which build.ps1 runs on its own

The gates import the standard library only and build nothing. A gate's own exit code decides: 0 passed, anything else
failed -- a gate that could not run is not a pass.
"""
from __future__ import annotations

import os
import subprocess
import sys
import time

sys.stdout.reconfigure(encoding="utf-8", errors="replace")

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

# (argv, what a failure means)
GATES = [
    (["tools/check_no_local_paths.py"], "a machine-local path or identifier is in a tracked file or an unpushed commit"),
    (["tools/check_comment_refs.py"], "a comment points at nothing, or by line number (docs/comment-rules.md)"),
    (["tools/check_comment_history.py"], "a comment gained history, a plan phase or a caller claim (docs/comment-rules.md)"),
    (["tools/verify/comment_impact.py", "--selftest"], "the comment-impact aid's own controls fail"),
    (["tools/verify/comment_only_diff.py", "--selftest"], "the comment-only proof's own controls fail"),
    (["tools/check_seh_filters.py"], "an SEH shim that calls the game's runtime lets CPU traps through (SehFilter.h)"),
    (["tools/verify/golden_samples.py", "check"], "a golden entry has no sample in the private repository, or the reverse"),
    (["tools/verify/mono_runtime_samples.py", "check"], "a game's Mono runtime no longer has the gchandle exports the backend pins with"),
    (["tools/verify/il2cpp_runtime_samples.py", "check"], "an IL2CPP runtime sample disagrees with the golden sample or the files it needs"),
    (["tools/check_pipe_commands.py"], "a pipe command and its reference in docs/pipe-protocol.md (shipped in dist) disagree"),
    (["tools/check_audit_control.py"], "the audit control table disagrees with the findings, the dev-log or its own summary"),
    (["tools/verify/test_check_no_local_paths.py"], "the identity guard's regression tests fail"),
]


def main() -> int:
    if "--list" in sys.argv:
        for argv, _ in GATES:
            print(" ".join(argv))
        return 0
    gates = [g for g in GATES if "--no-identity" not in sys.argv or "check_no_local_paths.py" not in g[0][0]]
    failed = []
    for argv, why in gates:
        t = time.time()
        r = subprocess.run([sys.executable, "-I", os.path.join(ROOT, argv[0]), *argv[1:]], cwd=ROOT,
                           stdin=subprocess.DEVNULL, capture_output=True, text=True, encoding="utf-8", errors="replace")
        ok = r.returncode == 0
        print(f"  {'ok  ' if ok else 'FAIL'}  {' '.join(argv):48} {time.time() - t:5.1f}s")
        if not ok:
            failed.append(argv[0])
            print(f"        {why}")
            for line in (r.stdout + r.stderr).splitlines():
                print(f"        {line}")
    print(f"{len(gates)} gate(s) run, {len(failed)} failed")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
