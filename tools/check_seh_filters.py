#!/usr/bin/env python3
"""Does every SEH shim that calls into the game's runtime use the runtime-call filter?

    uv run python tools/check_seh_filters.py     # gate: exit 1 on a shim with the wrong filter

A shim in dll/src/mono or dll/src/il2cpp whose __try body calls through a function pointer named `fn` enters Mono or
IL2CPP code, which can raise CPU traps and C++ exceptions besides memory faults; Seh::MemoryAccessExceptionFilter lets
those through, and nothing above a shim handles them (SehFilter.h).
"""
from __future__ import annotations

import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DIRS = ("dll/src/mono", "dll/src/il2cpp")
# A body has no nested braces, so a match never spans two shims.
SHIM = re.compile(r"__try\s*\{([^{}]*)\}\s*__except\s*\(([^{]*)\{")


def wrong_filters(text: str) -> list[int]:
    return [text.count("\n", 0, m.start()) + 1 for m in SHIM.finditer(text)
            if re.search(r"\bfn\s*\(", m[1]) and "MemoryAccessExceptionFilter" in m[2]]


def selftest() -> list[str]:
    cases = [("__try { return fn(k); } __except (Seh::MemoryAccessExceptionFilter(a, b)) { return 0; }", 1),
             ("__try { return fn(k); }\n__except ((c = GetExceptionCode()),\n Seh::MemoryAccessExceptionFilter(c, d)) {", 1),
             ("__try { return fn(k); } __except (Seh::RuntimeCallExceptionFilter(a, b)) { return 0; }", 0),
             ("__try { *out = *p; return true; } __except (Seh::MemoryAccessExceptionFilter(a, b)) { return false; }", 0)]
    return [src for src, want in cases if len(wrong_filters(src)) != want]


def main() -> int:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    if selftest():
        print("CHECK FAILED: the checker's own controls failed:", *selftest(), sep="\n    ")
        return 2
    bad, shims = [], 0
    for d in DIRS:
        for name in sorted(os.listdir(os.path.join(ROOT, d))):
            if name.endswith((".cpp", ".h")):
                with open(os.path.join(ROOT, d, name), encoding="utf-8-sig") as fh:
                    text = fh.read()
                shims += len(SHIM.findall(text))
                bad += [f"{d}/{name}:{n}" for n in wrong_filters(text)]
    if not shims:
        print("CHECK FAILED: no SEH shim was parsed")
        return 2
    if bad:
        print("CHECK FAILED: these shims call the runtime and must use Seh::RuntimeCallExceptionFilter:")
        print("\n".join("    " + b for b in bad))
        return 1
    print(f"CHECK OK: {shims} SEH shims, every runtime call has the runtime-call filter")
    return 0


if __name__ == "__main__":
    sys.exit(main())
