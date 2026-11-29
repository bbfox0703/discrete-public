#!/usr/bin/env python3
"""Gate: what a code COMMENT points at must still exist -- and a comment may not point by line number.

    uv run python tools/check_comment_refs.py            # gate mode: exit 1 on any finding
    uv run python tools/check_comment_refs.py --list     # every finding, grouped by check
    uv run python tools/check_comment_refs.py --selftest # the negative controls only (every run does them first)

WHY. Comments are not compiled, so nothing tells the author when what they describe moves: an in-repo `File.cpp:NNN`
reference goes stale with the next edit above it, and a .md name outlives the file. The rules are
docs/comment-rules.md. Three checks, over the comment text of every tracked code file under dll/ ui/ scripts/ tools/
(// /* */ /// in C++ / C# / Rust; the XAML, Lua, PowerShell and Python comments -- a Python docstring included --
through tools/comment_lang.py):

  LINE        an in-repo `File.ext:NNN` (or a bare `:NNN` that continues one, or stands alone = same file).
              Cite a function, a constant, a table row or a [TAG] instead: they move with the code. A line in
              ANOTHER codebase (UE engine source, CE's Pascal, a vendored library) stays allowed -- it is fixed
              for the version named beside it.
  REFS        a `name.md` no tracked file carries; `name.md §N` naming a heading that does not exist; a finding
              `[TAG-WITH-HYPHENS]` that no doc under docs/ (archive included) records.
              A line that names another repository or points under out/ is out of scope for the .md check.
  CSDOC       a `///` line ending in `</summary>` (alone or after the text) directly followed by a `/// <summary>`
              line: two doc blocks stacked on one member, so
              the first documents something else (a type was inserted between a comment and its target).
"""
from __future__ import annotations

import os
import re
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import comment_lang  # noqa: E402  (XAML / Lua / PowerShell / Python comments, docstrings included)

CODE_DIRS = ("dll/", "ui/", "scripts/", "tools/")
CODE_EXT = (".cpp", ".h", ".hpp", ".c", ".cs", ".rs", ".lua", ".py", ".CT", ".axaml", ".ps1")
C_LIKE = (".cpp", ".h", ".hpp", ".c", ".cs", ".rs")
OTHER_REPOS = re.compile(r"(?i)\b(AOBMaker|cheat-engine|UE5CEDumper|Il2CppDumper|Cpp2IL|BepInEx|libil2cpp|mono/mono)\b")
LINE_HISTORY = re.compile(r"(?i)\b(?:(?:until|before|prior to)\s+(?:build|commit|v?\d{3,}\b|20\d\d)|used to|"
                          r"(?:cited|named|quoted) as|believ\w*)")

FILELINE = re.compile(r"\b([A-Za-z_][\w.-]*\.(?:cpp|h|hpp|c|cs|rs|axaml|lua|py|CT|ps1|md))\s?:(\d{1,5})(?:\s*[-–]\s*\d{1,5})?\b")
ANYFILE = re.compile(r"\b([A-Za-z_][\w.-]*\.(?:cpp|h|hpp|c|cs|rs|axaml|lua|py|CT|ps1|md|pas|inc|java|ini|txt))\b")
BARE = re.compile(r"(?:(?<=\()|(?<=\s)|(?<=,)|(?<=\[)|(?<=/)|(?<=<c>))(:\d{2,5})(?:\s*[-–]\s*\d{2,5})?\b")
MDREF = re.compile(r"\b([\w.-]+\.md)\b(?:\s*§\s*([0-9]+(?:\.[0-9a-z]+)*))?")
TAG = re.compile(r"\[([A-Z][A-Z0-9]*(?:-[A-Z0-9]+)+)\]")


def read(p):
    with open(p, "rb") as f:
        return f.read().decode("utf-8-sig", errors="replace").replace("\r\n", "\n")


def tracked():
    r = subprocess.run(["git", "ls-files"], cwd=ROOT, capture_output=True, text=True, encoding="utf-8")
    files = [f for f in r.stdout.split("\n") if f]
    if r.returncode != 0 or not files:
        raise SystemExit("CHECK FAILED: git ls-files gave no file list")
    return files


def comment_text(path, lines):
    """Yield (lineno, comment text) -- line comments and block comments, per language."""
    ext = os.path.splitext(path)[1].lower()
    inblock = False
    for n, l in enumerate(lines, 1):
        if ext in C_LIKE:
            if inblock:
                e = l.find("*/")
                yield n, (l if e < 0 else l[:e])
                inblock = e < 0
                continue
            i, j = l.find("//"), l.find("/*")
            if i >= 0 and (j < 0 or i < j) and l[:i].count('"') % 2 == 0:
                yield n, l[i + 2:]
            elif j >= 0 and l[:j].count('"') % 2 == 0:
                e = l.find("*/", j + 2)
                yield n, (l[j + 2:] if e < 0 else l[j + 2:e])
                inblock = e < 0
        else:
            break
    if ext not in C_LIKE and comment_lang.handles(path):
        yield from comment_lang.comments(path, "\n".join(lines))


def headings(text):
    return set(re.findall(r"^#{1,6}\s+§?\s*([0-9]+(?:\.[0-9a-z]+)*)[.)\s]", text, re.M))


def scan_line(path, n, c, ctx, prior=""):
    """Every finding on one comment line: (check, path, n, detail). `prior` = the whole comment block above this line, so a
    bare `:NNN` continuing a file named on an earlier line (an engine header, say) is judged by THAT file."""
    out = []
    by_base, md_by_base, doc_text, heads = ctx
    # A narrow test: "before" / "until" alone is ordinary prose ("assigned at :572 BEFORE create_directories").
    line_history = bool(LINE_HISTORY.search(c))
    # --- LINE: in-repo file:line, plus bare :NNN that continues an in-repo ref or stands alone (same file)
    last_is_repo = None
    spans = []
    for m in FILELINE.finditer(c):
        base = m.group(1).lower()
        spans.append((m.start(), m.end(), base in by_base))
        if base in by_base and not base.endswith(".md") and not line_history:
            out.append(("LINE", path, n, m.group(0)))
    for m in BARE.finditer(c):
        if any(s <= m.start() < e for s, e, _ in spans):
            continue
        prev = [(s, e, inrepo) for s, e, inrepo in spans if e <= m.start()]
        prior_file = [f for f in ANYFILE.finditer(c[:m.start()])]
        if prev:
            inrepo = prev[-1][2]
        elif prior_file:
            inrepo = prior_file[-1].group(1).lower() in by_base
        else:
            above = list(ANYFILE.finditer(prior))
            inrepo = above[-1].group(1).lower() in by_base if above else True   # none anywhere = this file
        if inrepo and not line_history:
            out.append(("LINE", path, n, m.group(1)))
    # --- REFS
    other_repo = (bool(OTHER_REPOS.search(c)) or "out/" in c or "out\\" in c
                  or "not in this repo" in c)
    for m in MDREF.finditer(c):
        name, sec = m.group(1), m.group(2)
        key = name.lower()
        if key not in md_by_base:
            if not other_repo:
                out.append(("REFS", path, n, f"{name}: no tracked file of that name"))
        elif sec and sec not in heads.get(md_by_base[key], set()):
            out.append(("REFS", path, n, f"{name} §{sec}: no such heading"))
    for m in TAG.finditer(c):
        t = m.group(1)
        if len(t) < 6 or not re.search(r"[A-Z]{2}", t):
            continue
        if t not in doc_text:
            out.append(("REFS", path, n, f"[{t}]: no doc under docs/ records it"))
    return out


def run(root):
    files = tracked()
    by_base = {}
    for f in files:
        by_base.setdefault(os.path.basename(f).lower(), []).append(f)
    md_by_base = {os.path.basename(f).lower(): f for f in files if f.endswith(".md")}
    doc_text = "\n".join(read(os.path.join(root, f)) for f in files
                         if f.startswith("docs/") and f.endswith(".md"))
    heads = {f: headings(read(os.path.join(root, f))) for f in files if f.endswith(".md")}
    ctx = (by_base, md_by_base, doc_text, heads)
    findings = []
    for f in files:
        if not (f.startswith(CODE_DIRS) and f.endswith(CODE_EXT)) or f == "tools/check_comment_refs.py":
            continue
        lines = read(os.path.join(root, f)).split("\n")
        above, last_n = [], -1
        for n, c in comment_text(f, lines):
            if n != last_n + 1:
                above = []
            findings += scan_line(f, n, c, ctx, " ".join(above))
            above.append(c); last_n = n
        if f.endswith(".cs"):
            prev = None
            for n, l in enumerate(lines, 1):
                s = l.strip()
                if not s:
                    continue
                if csdoc_stacked(prev, s):
                    findings.append(("CSDOC", f, n, "a second <summary> block right after one: the first documents another member"))
                prev = s
    return findings


def csdoc_stacked(prev, line):
    """Two C# doc blocks stacked on one member: a /// line that ends a <summary> -- on its own line or after the text
    -- directly followed by a /// line that opens another."""
    return (prev is not None and prev.startswith("///") and prev.endswith("</summary>")
            and line.startswith("///") and line[3:].lstrip().startswith("<summary>"))


def selftest():
    ctx = ({"genau.cpp": ["dll/src/Genau.cpp"], "working-lessons.md": ["docs/working-lessons.md"]},
           {"working-lessons.md": "docs/working-lessons.md"}, "[REAL-TAG-2026-01-01]",
           {"docs/working-lessons.md": {"3", "3.wc"}})
    cases = [
        ("Genau.cpp:788 is where it happens", "LINE", True),
        ("see the jump at :528 below", "LINE", True),
        ("CEFuncProc.pas:1346 / :1360 in CE 7.5", "LINE", False),
        ("UnrealNames.cpp@5.4 line 2017", "LINE", False),
        ("Genau.cpp:170/:282 hold it", "LINE", True),
        ("see :170/:282 below", "LINE", True),
        ("(Cited as Genau.cpp:246 until build 3262; it drifted)", "LINE", False),
        ("assigned at :572 BEFORE create_directories at :574", "LINE", True),
        ("whose dedupe (<c>:358</c>) swallows it", "LINE", True),
        ("the lock must be taken before WalkSparseDelegateBindings (Genau.cpp:6284) runs", "LINE", True),
        ("this used to point at Genau.cpp:4410", "LINE", False),
        ("UE5CEDumper's docs: Scan-Internals.md §16", "REFS", False),
        ("report.md, not in this repo", "REFS", False),
        ("see aot-pitfalls.md for the list", "REFS", True),
        ("see working-lessons.md §3.wc", "REFS", False),
        ("see working-lessons.md §9.zz", "REFS", True),
        ("closed by [REAL-TAG-2026-01-01]", "REFS", False),
        ("closed by [GHOST-TAG-2026-01-01]", "REFS", True),
        ("AOBMaker's API-CEPlugin.md says so", "REFS", False),
    ]
    bad = 0
    got = any(k == "LINE" for k, *_ in scan_line("dll/src/X.cpp", 2, ":85  the mask", ctx, "UObjectArray.h:84 says"))
    if got:
        bad += 1
        print("SELFTEST FAILED: a bare :NNN continuing an engine header on the line above was flagged")
    for text, check, want in cases:
        got = any(k == check for k, *_ in scan_line("dll/src/X.cpp", 1, text, ctx))
        if got != want:
            bad += 1
            print(f"SELFTEST FAILED: {check} on {text!r}: expected {want}, got {got}")
    for prev, line, want in [("/// </summary>", "/// <summary>", True),
                             ("/// <summary>Says what it does.</summary>", "/// <summary>The next one.", True),
                             ("/// <summary>One line.</summary>", "public int X { get; }", False),
                             ("/// </summary>", "/// <remarks>", False),
                             ("/// the text, still inside", "/// <summary>", False)]:
        if csdoc_stacked(prev, line) != want:
            bad += 1
            print(f"SELFTEST FAILED: CSDOC on {prev!r} then {line!r}: expected {want}")
    return bad


def main():
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    if selftest():
        print("check_comment_refs: its own negative controls fail -- the verdict below would lie.")
        return 2
    if "--selftest" in sys.argv:
        print("selftest OK")
        return 0
    findings = run(ROOT)
    by = {}
    for k, f, n, d in findings:
        by.setdefault(k, []).append((f, n, d))
    if "--list" in sys.argv or findings:
        for k in ("LINE", "REFS", "CSDOC"):
            v = by.get(k, [])
            print(f"== {k}: {len(v)}")
            for f, n, d in (v if "--list" in sys.argv else v[:15]):
                print(f"   {f}:{n}  {d}")
    if findings:
        print(f"CHECK FAILED: {len(findings)} comment reference(s) point at nothing, or by line number. "
              "See docs/comment-rules.md; cite a function / constant / [TAG] instead of a line.")
        return 1
    print("CHECK OK: no in-repo line numbers, every .md / § / [TAG] resolves")
    return 0


if __name__ == "__main__":
    sys.exit(main())
