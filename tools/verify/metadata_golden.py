#!/usr/bin/env python3
"""Metadata parser regression gate: metadata-cli output must match the recorded golden hashes.

Every check below runs metadata-cli.exe (Rust parser, dll/rust/src/metadata)
and compares exit code, stdout and stderr (or the files it wrote), as SHA-256,
with metadata_golden.json next to this file. How the recorded output was proven
is in docs/rust-core.md ("Fallback / removal").

    uv run python -I tools/verify/metadata_golden.py                    # every golden sample
    uv run python -I tools/verify/metadata_golden.py <global-metadata.dat> [...]
    uv run python -I tools/verify/metadata_golden.py --cli-dir build/cli-debug/bin -j 7
    uv run python -I tools/verify/metadata_golden.py --record           # add missing entries (see below)

Fixtures: the golden samples of the private repository (golden_samples.py),
which keep an entry testable after the game itself has updated or is gone. An
installed game is read only when its path is given. Build metadata-cli first with
`build.cmd cli` (build/cli-release/bin/); `build.cmd test` builds it itself.

Entries are keyed by the SHA-256 of the global-metadata.dat file plus the
GameAssembly.dll next to it (types / symbols read the binary too), and every
path the CLI echoes (metadata file, GameAssembly.dll, install root, output
prefix) is masked before hashing, so the same game build checks from any
install location and other builds report SKIP. Checks inside a fixture are
keyed by position ("type[017]"), never by a game's class / method / field
names; each entry carries only the game's folder name as a hint (as
r2_golden.json does). A mismatch prints the real label from the local run.

An entry's `not_recorded` list names checks whose hash was dropped because the
behaviour they cover changed and no copy of that game build was at hand to
record the new output from. They run and are reported as not recorded, and fail
nothing; a check that is in neither list is an error.

Coverage, per fixture:
  dump-parser          every public Parser method, plus out-of-range probes
  check-identity       exit code only: each type is found by image + token and by
                       its declaring chain, and none of them finds another type
  info / stats / types (with and without GameAssembly enrichment) /
  methods / images     the user-facing JSON commands
  type <ns> <name>     well-known types + a deterministic sample of types, and a few
                       types with their GameAssembly, which decodes the default values
  method <ns> <t> <m>  a deterministic sample of methods (parameters)
                       A name that several types have goes in as the index of its first
                       type, which is the one the samples and the recorded output mean.
  ambiguous names      no recorded hash: a sample of them is refused by `type` and
                       `method` with every type listed, and each spelling listed leads
                       to its type or to a shorter list that still has it
  symbols              the symbol pipeline: console output (output prefix
                       masked) and its three output files; for v24.0 / v24.1,
                       which have no codeGenModules, the refusal and no files

--record adds the entries (and the `not_recorded` checks) that have no hash yet
and refuses to touch a recorded one; --record --rebaseline overwrites those too
and prints every change. Only record from a build whose output you have
independently proven correct -- a changed hash means the behaviour changed, and
recording it blesses the change. --exe checks another binary against the
recorded hashes and skips the Rust-marker guard.

Exit code: 0 = every checked fixture matches, 1 = mismatch, 2 = setup error or
nothing was actually compared.
"""

from __future__ import annotations

import argparse
import concurrent.futures
import hashlib
import json
import os
import re
import subprocess
import sys
import tempfile
import time
from dataclasses import dataclass, field
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))   # `python -I` leaves the script's own folder out
from golden_samples import unpacked_fixtures  # noqa: E402

REPO = HERE.parents[1]
GOLDEN = HERE / "metadata_golden.json"
EXE = "metadata-cli.exe"
# Present only when the Rust parser is linked: the panic-guard label of the
# Rust load entry point (dll/rust/src/metadata/ffi.rs).
RUST_MARKER = b"dc_md_load_path_w"
TYPE_SAMPLES = 150
METHOD_SAMPLES = 60
WELL_KNOWN_TYPES = [
    ("System", "Int32"), ("System", "String"), ("System", "Single"),
    ("UnityEngine", "Vector3"), ("UnityEngine", "GameObject"), ("UnityEngine", "Mathf"),
]
# Their default values: an enum's, and constants of several widths where the game keeps them.
TYPES_WITH_BINARY = [("System", "DayOfWeek"), ("System", "Int32"), ("System", "Double"), ("System", "Math")]
AMBIGUOUS_NAMES = 5
AMBIGUOUS_PICKS = 3     # listed types tried per ambiguous name
# One type of the list that metadata-cli prints for an ambiguous name.
CANDIDATE = re.compile(r'^  index:(\d+)  (.+?)  "(.*?)" "(.*)"$', re.M)
SYMBOL_EXTS = (".dd64", ".ghidra.txt", ".idc")
# metadata-cli's sub-version labels without codeGenModules, which the symbol pipeline needs.
NO_SYMBOLS = ("v24.0", "v24.1")


@dataclass
class Check:
    key: str           # stored in the JSON: position-based, no game names
    label: str         # printed locally on a mismatch
    digest: str


@dataclass
class Result:
    fixture: str
    key: str = ""
    hint: str = ""
    checks: list[Check] = field(default_factory=list)
    errors: list[str] = field(default_factory=list)
    status: str = "PASS"            # PASS / FAIL / SKIP / REC
    notes: list[str] = field(default_factory=list)
    not_recorded: list[str] = field(default_factory=list)   # check labels, not compared
    seconds: float = 0.0


def file_sha256(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def run_digest(code: int, out: bytes, err: bytes) -> str:
    """One hash over exit code, stdout and stderr (the differential compared all three)."""
    h = hashlib.sha256()
    h.update(b"code=%d\n" % code)
    h.update(b"out=%d\n" % len(out))
    h.update(out)
    h.update(b"err=%d\n" % len(err))
    h.update(err)
    return h.hexdigest()


def sample_evenly(items: list, n: int) -> list:
    if len(items) <= n:
        return items
    step = len(items) / n
    return [items[int(i * step)] for i in range(n)]


def json_lines(data: bytes) -> list[dict]:
    rows = []
    for line in data.splitlines():
        line = line.strip()
        if line:
            try:
                rows.append(json.loads(line))
            except json.JSONDecodeError:
                pass  # non-JSON noise is still covered by the hash
    return rows


def fixture_key(fixture: Path) -> tuple[str, str]:
    """(key, hint): metadata hash + GameAssembly.dll hash ('none' if absent)."""
    md = file_sha256(fixture)
    ga = "none"
    parts = [x.lower() for x in fixture.parts]
    if (len(parts) >= 5 and parts[-1] == "global-metadata.dat" and parts[-2] == "metadata"
            and parts[-3] == "il2cpp_data" and parts[-4].endswith("_data")):
        dll = fixture.parents[3] / "GameAssembly.dll"
        if dll.is_file():
            ga = file_sha256(dll)
        hint = fixture.parents[3].name
    else:
        hint = fixture.parent.name
    return f"{md}+{ga}", hint


def path_masks(fixture: Path, prefix: Path) -> list[tuple[bytes, bytes]]:
    """Byte patterns -> placeholder for every machine-specific path the CLI can
    echo: `types` prints the GameAssembly.dll it read, `symbols` the binary,
    the metadata file, the install root and its output prefix. Without this the
    hashes would bind the golden to one install location. Longest first, each
    raw, with forward slashes and JSON-escaped, in UTF-8 and the ANSI code page."""
    paths = [(str(prefix), b"<prefix>"), (str(fixture), b"<metadata>")]
    if len(fixture.parents) > 3:
        root = fixture.parents[3]
        paths += [(str(root / "GameAssembly.dll"), b"<gameassembly>"), (str(root), b"<root>")]
    # The CLI canonicalises what it opens (a junction or symlink prints its
    # target), so mask the real paths too.
    paths += [(os.path.realpath(text), token) for text, token in paths]
    masks: list[tuple[bytes, bytes]] = []
    for text, token in paths:
        for form in (text.replace("\\", "\\\\"), text, text.replace("\\", "/")):
            for enc in ("utf-8", "mbcs"):
                try:
                    b = form.encode(enc)
                except (UnicodeEncodeError, LookupError):
                    continue
                if (b, token) not in masks:
                    masks.append((b, token))
    masks.sort(key=lambda m: len(m[0]), reverse=True)
    return masks


def apply_masks(data: bytes, masks: list[tuple[bytes, bytes]]) -> bytes:
    for pat, token in masks:
        data = data.replace(pat, token)
    return data


def ambiguity_errors(exe: Path, spec: str, rows_of: dict[tuple[str, str], list[int]]) -> list[str]:
    """What is wrong with how an ambiguous type name is refused, and with the spellings offered for it."""
    def ask(*args: str) -> tuple[int, bytes, dict[int, tuple[str, str]]]:
        p = subprocess.run([str(exe), "--no-binary", *args], stdout=subprocess.PIPE, stderr=subprocess.PIPE, check=False)
        text = p.stderr.decode("utf-8", "replace").replace("\r\n", "\n")
        return p.returncode, p.stdout, {int(i): (ns, chain) for i, _, ns, chain in CANDIDATE.findall(text)}

    bad = []
    for (ns, name), rows in sample_evenly([x for x in rows_of.items() if len(x[1]) > 1], AMBIGUOUS_NAMES):
        for args in (["type", spec, ns, name], ["method", spec, ns, name, ".ctor"]):
            code, out, listed = ask(*args)
            if code != 1 or out or sorted(listed) != rows:
                bad.append(f"{args[0]} {ns}.{name}: {len(rows)} types, expected a refusal that lists them, got exit "
                           f"code {code}, {len(out)} bytes of output and {len(listed)} types")
        for row, (outer_ns, chain) in sample_evenly(sorted(listed.items()), AMBIGUOUS_PICKS):
            code, out, again = ask("type", spec, "", f"index:{row}")
            if code != 0 or json_lines(out)[0]["index"] != row:
                bad.append(f"type index:{row}: does not lead to that type (exit code {code})")
            code, out, again = ask("type", spec, outer_ns, chain)
            if (json_lines(out)[0]["index"] != row) if code == 0 else (row not in again or len(again) > len(rows)):
                bad.append(f"type {outer_ns}.{chain}: does not lead to type {row} (exit code {code})")
    return bad


def run_fixture(fixture: Path, exe: Path, work: Path) -> Result:
    res = Result(str(fixture))
    t0 = time.perf_counter()
    res.key, res.hint = fixture_key(fixture)
    spec = str(fixture)
    prefix = work / "sym"
    masks = path_masks(fixture, prefix)

    def run(key: str, label: str, args: list[str], must_succeed: bool = False) -> bytes:
        p = subprocess.run([str(exe), *args], stdout=subprocess.PIPE, stderr=subprocess.PIPE, check=False)
        # Identical failures would otherwise "pass" without exercising anything.
        if must_succeed and p.returncode != 0:
            res.errors.append(f"{label}: expected success, exit code {p.returncode}: {p.stderr[:300]!r}")
        res.checks.append(Check(key, label, run_digest(p.returncode, apply_masks(p.stdout, masks),
                                                       apply_masks(p.stderr, masks))))
        return p.stdout

    run("dump-parser", "dump-parser", ["dump-parser", spec], must_succeed=True)
    # Its own verdict, so it has no recorded hash: every type leads back to itself.
    p = subprocess.run([str(exe), "check-identity", spec], stdout=subprocess.PIPE, stderr=subprocess.PIPE, check=False)
    if p.returncode != 0:
        res.errors.append(f"check-identity: exit code {p.returncode}: {p.stdout[:300]!r} {p.stderr[:300]!r}")
    info = json_lines(run("info", "info", ["info", spec], must_succeed=True))
    refuses_symbols = bool(info) and info[0].get("v24_sub_version") in NO_SYMBOLS
    run("stats", "stats", ["stats", spec])
    run("types-no-binary", "types --no-binary", ["--no-binary", "types", spec])
    types_out = run("types", "types", ["types", spec])
    methods_out = run("methods", "methods", ["methods", spec])
    run("images", "images", ["images", spec])

    type_rows = json_lines(types_out)
    rows_of: dict[tuple[str, str], list[int]] = {}
    for t in type_rows:
        rows_of.setdefault((t.get("namespace", ""), t.get("name", "")), []).append(t["index"])
    res.errors.extend(ambiguity_errors(exe, spec, rows_of))

    def named(ns: str, name: str) -> list[str]:
        rows = rows_of.get((ns, name), [])
        return ["", f"index:{rows[0]}"] if len(rows) > 1 else [ns, name]

    types = [(t.get("namespace", ""), t.get("name", "")) for t in type_rows if t.get("field_count", 0) > 0]
    for i, (ns, name) in enumerate(WELL_KNOWN_TYPES + sample_evenly(types, TYPE_SAMPLES)):
        run(f"type[{i:03d}]", f"type {ns}.{name}", ["--no-binary", "type", spec, *named(ns, name)])
    for i, (ns, name) in enumerate(TYPES_WITH_BINARY):
        run(f"type-binary[{i:03d}]", f"type {ns}.{name} (with GameAssembly)", ["type", spec, *named(ns, name)])

    methods = [(m.get("declaring_namespace", ""), m.get("declaring_type", ""), m.get("name", ""))
               for m in json_lines(methods_out) if m.get("parameter_count", 0) > 0]
    for i, (ns, ty, mn) in enumerate(sample_evenly(methods, METHOD_SAMPLES)):
        run(f"method[{i:03d}]", f"method {ns}.{ty}::{mn}", ["method", spec, *named(ns, ty), mn])

    # symbols writes <prefix>.dd64 / .ghidra.txt / .idc; its console output
    # echoes the prefix (a temp path) and the game paths, masked like the rest.
    for ext in SYMBOL_EXTS:
        Path(str(prefix) + ext).unlink(missing_ok=True)
    p = subprocess.run([str(exe), "symbols", spec, str(prefix)],
                       stdout=subprocess.PIPE, stderr=subprocess.PIPE, check=False)
    if refuses_symbols != (p.returncode != 0):
        res.errors.append(f"symbols: expected {'a refusal' if refuses_symbols else 'success'}, exit code "
                          f"{p.returncode}: {p.stderr[-300:]!r}")
    res.checks.append(Check("symbols-console", "symbols (console)",
                            run_digest(p.returncode, apply_masks(p.stdout, masks),
                                       apply_masks(p.stderr, masks))))
    for ext in SYMBOL_EXTS:
        out = Path(str(prefix) + ext)
        if refuses_symbols:
            if out.exists():
                res.errors.append(f"symbols {ext}: written although the pipeline refused")
            continue
        if not out.exists():
            res.errors.append(f"symbols {ext}: missing output")
            continue
        res.checks.append(Check(f"symbols{ext}", f"symbols {ext}", file_sha256(out)))
    res.seconds = time.perf_counter() - t0
    return res


def judge(res: Result, golden: dict) -> None:
    if res.errors:
        res.status = "FAIL"
        res.notes.extend(res.errors)
        return
    want = golden.get(res.key)
    if want is None:
        res.status = "SKIP"
        res.notes.append("no golden entry for this fixture (different game build?)")
        return
    have = {c.key: c for c in res.checks}
    want_checks = want.get("checks", {})
    for k in sorted(set(have) | set(want_checks)):
        if k not in want_checks and k in want.get("not_recorded", ()):
            res.not_recorded.append(f"{k} ({have[k].label})")
        elif k not in want_checks:
            res.notes.append(f"{k} ({have[k].label}): not in the golden entry")
        elif k not in have:
            res.notes.append(f"{k}: in the golden entry but not produced by this run")
        elif have[k].digest != want_checks[k]:
            res.notes.append(f"{k} ({have[k].label}): sha256 {have[k].digest[:16]}.. != golden "
                             f"{want_checks[k][:16]}..")
    if res.notes:
        res.status = "FAIL"


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("fixtures", nargs="*", help="global-metadata.dat paths (default: the golden samples)")
    ap.add_argument("--cli-dir", default=str(REPO / "build" / "cli-release" / "bin"),
                    help="directory holding metadata-cli.exe")
    ap.add_argument("--exe", help="check this binary instead (skips the Rust-marker guard; not with --record)")
    ap.add_argument("-j", "--jobs", type=int, default=max(1, min(4, os.cpu_count() or 1)))
    ap.add_argument("--record", action="store_true",
                    help="add missing fixture entries and not-recorded checks into metadata_golden.json "
                         "(refuses to overwrite changed hashes without --rebaseline)")
    ap.add_argument("--rebaseline", action="store_true",
                    help="with --record: explicitly allow overwriting existing changed golden entries and print the diff")
    args = ap.parse_args()

    if args.rebaseline and not args.record:
        print("--rebaseline requires --record", file=sys.stderr)
        return 2
    if args.exe and args.record:
        print("--exe cannot be combined with --record", file=sys.stderr)
        return 2
    exe = Path(args.exe) if args.exe else Path(args.cli_dir) / EXE
    if not exe.exists():
        print(f"missing {exe} -- run `build.cmd cli` first", file=sys.stderr)
        return 2
    if not args.exe and RUST_MARKER not in exe.read_bytes():
        print(f"{exe} does not contain the Rust parser (marker {RUST_MARKER!r} missing)", file=sys.stderr)
        return 2
    fixtures = args.fixtures or unpacked_fixtures()
    if not fixtures:
        print("no fixtures: check out the private repository (golden_samples.py) or pass global-metadata.dat paths",
              file=sys.stderr)
        return 2
    missing = [f for f in fixtures if not Path(f).is_file()]
    if missing:
        print("missing fixture(s):\n  " + "\n  ".join(missing), file=sys.stderr)
        return 2
    seen, unique = set(), []
    for f in fixtures:
        k = os.path.normcase(str(Path(f).absolute()))
        if k not in seen:
            seen.add(k)
            unique.append(Path(f).absolute())

    golden_doc = json.loads(GOLDEN.read_text(encoding="utf-8")) if GOLDEN.exists() else {"entries": {}}
    golden_doc["about"] = (
        "SHA-256 per metadata-cli check, recorded from the Rust parser after metadata_rust_diff.py "
        "proved it byte-identical to the legacy C++ MetadataParser.cpp (legacy last in 5748299); "
        "the symbols* checks were recorded again after method pointers were looked up by token RID, and after "
        "labels shared by several addresses got their assembly's name. "
        "Entries are keyed by sha256(global-metadata.dat)+sha256(GameAssembly.dll); checks by "
        "position, never by game names. Maintained by tools/verify/metadata_golden.py --record.")
    golden = golden_doc.setdefault("entries", {})
    if not golden and not args.record:
        print(f"{GOLDEN} has no entries -- nothing to compare against", file=sys.stderr)
        return 2

    t0 = time.perf_counter()
    with tempfile.TemporaryDirectory(prefix="metadata_golden_") as root:
        jobs = {}
        with concurrent.futures.ThreadPoolExecutor(max_workers=max(1, args.jobs)) as pool:
            for i, f in enumerate(unique):
                work = Path(root) / f"fixture{i:02d}"
                work.mkdir()
                jobs[pool.submit(run_fixture, f, exe, work)] = f
            results = [fut.result() for fut in concurrent.futures.as_completed(jobs)]
    results.sort(key=lambda r: r.fixture)

    for r in results:
        if args.record:
            r.status = "FAIL" if r.errors else "REC"
            r.notes.extend(r.errors)
        else:
            judge(r, golden)
    fails = sum(r.status == "FAIL" for r in results)
    for r in results:
        print(f"[{r.status}] {len(r.checks):4d} checks {r.seconds:6.1f}s  {r.fixture}")
        if r.not_recorded:
            print(f"    - not recorded, not compared: {', '.join(r.not_recorded)}")
        for n in r.notes[:20]:
            print(f"    - {n}")
        if len(r.notes) > 20:
            print(f"    ... {len(r.notes) - 20} more")

    if args.record:
        if fails:
            print("\nnot recorded: fix the failing fixture(s) first", file=sys.stderr)
            return 1
        added, rebaselined, unchanged = 0, 0, 0
        blocked: list[str] = []
        for r in results:
            new_checks = {c.key: c.digest for c in r.checks}
            old_entry = golden.get(r.key)
            if old_entry is None:
                golden[r.key] = {"fixture": r.hint, "checks": new_checks}
                added += 1
                continue
            old_checks = old_entry.get("checks", {})
            # Checks without a hash are filled in; that overwrites nothing.
            filled = [k for k in old_entry.get("not_recorded", []) if k in new_checks and k not in old_checks]
            for k in filled:
                old_checks[k] = new_checks[k]
            if filled:
                left = [k for k in old_entry["not_recorded"] if k not in old_checks]
                del old_entry["not_recorded"]
                if left:
                    old_entry["not_recorded"] = left
                old_entry["checks"] = {k: old_checks[k] for k in [*new_checks, *old_checks] if k in old_checks}
                old_checks = old_entry["checks"]
                print(f"\n[FILLED] {r.fixture}: {', '.join(filled)}")
            diffs: list[str] = []
            label_by_key = {c.key: c.label for c in r.checks}
            for k in sorted(set(old_checks) | set(new_checks)):
                if k not in old_checks:
                    diffs.append(f"  + {k} ({label_by_key.get(k, k)}): added {new_checks[k][:16]}..")
                elif k not in new_checks:
                    diffs.append(f"  - {k}: removed (was {old_checks[k][:16]}..)")
                elif old_checks[k] != new_checks[k]:
                    diffs.append(f"  ~ {k} ({label_by_key.get(k, k)}): {old_checks[k][:16]}.. -> {new_checks[k][:16]}..")
            if not diffs:
                if filled:
                    added += 1
                else:
                    unchanged += 1
                continue
            if not args.rebaseline:
                blocked.append(f"{r.fixture} ({r.key[:16]}..): {len(diffs)} check(s) changed:\n" + "\n".join(diffs[:20]))
                continue
            print(f"\n[REBASELINE] {r.fixture} ({len(diffs)} check(s) changed):")
            for d in diffs[:20]:
                print(d)
            if len(diffs) > 20:
                print(f"  ... {len(diffs) - 20} more")
            golden[r.key] = {"fixture": r.hint, "checks": new_checks}
            rebaselined += 1
        if blocked:
            print("\nrefusing to overwrite existing golden entries without --rebaseline:", file=sys.stderr)
            for b in blocked:
                print(b, file=sys.stderr)
            return 1
        golden_doc["entries"] = dict(sorted(golden.items()))
        GOLDEN.write_text(json.dumps(golden_doc, indent=1) + "\n", encoding="utf-8", newline="\n")
        print(f"\nrecorded into {GOLDEN}: {added} added, {rebaselined} rebaselined, {unchanged} unchanged")
        return 0

    compared = sum(r.status == "PASS" for r in results)
    skips = sum(r.status == "SKIP" for r in results)
    checks = sum(len(r.checks) - len(r.not_recorded) for r in results if r.status == "PASS")
    print(f"\n{len(results)} fixture(s): {compared} matched golden ({checks} checks), {skips} skipped, "
          f"{fails} failed, {time.perf_counter() - t0:.1f}s")
    if fails:
        return 1
    if compared == 0:
        print("nothing was compared against a golden hash", file=sys.stderr)
        return 2
    return 0


if __name__ == "__main__":
    sys.exit(main())
