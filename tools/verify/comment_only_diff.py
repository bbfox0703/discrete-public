#!/usr/bin/env python3
"""Did an edit touch only comments? Compares each file's code -- comments removed -- with a git revision.

    uv run python tools/verify/comment_only_diff.py                   # every modified source file in SCOPES (C++, C#, and
                                                           # tools/comment_lang.py's XAML / Lua / PowerShell / Python)
    uv run python tools/verify/comment_only_diff.py FILE [FILE ...]   # just these
    uv run python tools/verify/comment_only_diff.py --base REF ...    # against REF instead of HEAD
    uv run python tools/verify/comment_only_diff.py --selftest

For a comment clean-up (docs/comment-rules.md): the code of a file -- every line with its // tail and /* */
parts removed, blank lines dropped, whitespace runs collapsed -- must be identical before and after. A changed string
literal, identifier, token or preprocessor line is reported with the first line where the code differs, and the exit
code is 1. Exit 0 only when every file compared is comment-only; exit 2 when git failed and nothing was compared.
"""
from __future__ import annotations

import argparse
import contextlib
import io
import os
import re
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.join(ROOT, "tools"))
import comment_lang  # noqa: E402  (XAML / Lua / PowerShell / Python)

SCOPES = ("dll/", "ui/", "scripts/", "tools/")
EXTS = (".h", ".cpp", ".c", ".cs", ".rs") + comment_lang.EXTS

RUST_CHAR = re.compile(r"'(?:[^\\']|\\.)'")


def multiline_string(line: str, i: int, ext: str) -> tuple[int, re.Pattern] | None:
    """When the quote at line[i] opens a string that may run over several lines: where its text starts, and a pattern
    that matches from there through its end. None for an ordinary string."""
    before = line[:i]
    if ext == ".cs":
        if before.endswith(("@", "@$")):                  # verbatim: "" is a quote inside it
            return i + 1, re.compile(r'(?:[^"]|"")*"(?!")')
        run = re.match(r'"{3,}', line[i:])
        if run:
            return i + run.end(), re.compile(".*?" + run.group())
    elif ext == ".rs":
        m = re.search(r"(?<!\w)[bc]?r(#*)$", before)
        if m:
            return i + 1, re.compile('.*?"' + m.group(1))
        return i + 1, re.compile(r'(?:[^"\\]|\\.)*"')     # any string may go on past the end of its line
    elif re.search(r"(?<!\w)(?:u8|[uUL])?R$", before):
        m = re.match(r'"([^()\\\s]{0,16})\(', line[i:])
        if m:
            return i + m.end(), re.compile(".*?" + re.escape(")" + m.group(1) + '"'))
    return None


def code_lines(text: str, ext: str) -> list[str]:
    """The code of a C++ / C# / Rust source, comments removed: one entry per non-blank line, whitespace runs collapsed.
    A scanner, not a parser: a quote opens a string, a backslash escapes inside one, a ' opens a char literal
    (in Rust it is a lifetime more often, so there it opens one only when it closes behind a single character). A raw or
    verbatim string, and any Rust one, is code to its end, on whatever line that is."""
    out: list[str] = []
    in_block = False
    string_end: re.Pattern | None = None
    for line in text.splitlines():
        i, n, quote, code = 0, len(line), None, []
        if in_block:
            end = line.find("*/")
            if end < 0:
                continue
            in_block = False
            i = end + 2
        start = i
        while i < n:
            c = line[i]
            if string_end:
                m = string_end.match(line, i)
                if m:
                    string_end = None
                i = m.end() if m else n
                continue
            if quote:
                if c == "\\":
                    i += 2
                    continue
                if c == quote:
                    quote = None
            elif c == '"' and (opened := multiline_string(line, i, ext)):
                i, string_end = opened
                continue
            elif c == '"' or (c == "'" and ext != ".rs"):
                quote = c
            elif c == "'" and (m := RUST_CHAR.match(line, i)):
                i = m.end()
                continue
            elif line.startswith("//", i):
                break
            elif line.startswith("/*", i):
                code.append(line[start:i])
                end = line.find("*/", i + 2)
                if end < 0:
                    in_block = True
                    start = n
                    break
                i = end + 2
                start = i
                continue
            i += 1
        code.append(line[start:i] if start <= i else "")
        joined = re.sub(r"\s+", " ", "".join(code)).strip()
        if joined:
            out.append(joined)
    return out


def git(*args: str) -> str:
    r = subprocess.run(["git", *args], cwd=ROOT, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if r.returncode:                                      # an empty answer here would read as "nothing changed"
        print(f"comment_only_diff: git failed, nothing was compared: {r.stderr.strip()}", file=sys.stderr)
        raise SystemExit(2)
    return r.stdout


def changed_files(base: str) -> list[str]:
    names = git("diff", "--name-only", base, "--").splitlines()
    return [n for n in names if n.startswith(SCOPES) and n.lower().endswith(EXTS)]


def file_code(rel: str, text: str) -> list[str]:
    ext = os.path.splitext(rel)[1].lower()
    return comment_lang.code(rel, text) if comment_lang.handles(rel) else code_lines(text, ext)


# (extension, before, after, whether the two differ in comments only)
SELFTEST = [
    (".cs", "x = 1; // a", "x = 1; // b", True),
    (".cs", 's = "http://a";', 's = "http://b";', False),
    (".cs", 's = """\n  // a\n  """; // c', 's = """\n  // b\n  """; // c', False),
    (".cs", 's = $$"""\n  /* a */\n  """;', 's = $$"""\n  /* b */\n  """;', False),
    (".cs", 's = """\n  "" x\n  """; // a', 's = """\n  "" x\n  """; // b', True),
    (".cs", 's = @"\n// a";', 's = @"\n// b";', False),
    (".cs", 's = $@"\n""// a";', 's = $@"\n""// b";', False),
    (".cs", 's = @"C:\\"; // a', 's = @"C:\\"; // b', True),
    (".cpp", 's = R"(\n// a\n)"; // c', 's = R"(\n// b\n)"; // c', False),
    (".cpp", 's = u8R"x(\n)" // a\n)x";', 's = u8R"x(\n)" // b\n)x";', False),
    (".h", 's = R"(\n"\n)"; // a', 's = R"(\n"\n)"; // b', True),
    (".rs", 's = r#"\n" // a\n"#;', 's = r#"\n" // b\n"#;', False),
    (".rs", 's = br"\\"; // a', 's = br"\\"; // b', True),
    (".rs", 's = "\n// a\n";', 's = "\n// b\n";', False),
    (".rs", 's = "\\"\n"; // a', 's = "\\"\n"; // b', True),
    (".rs", "c == '\"' // a", "c == '\"' // b", True),
    (".rs", "c == '\\\"' // a", "c == '\\\"' // b", True),
    (".rs", "fn f<'a>(x: &'a str) // a", "fn f<'a>(x: &'a str) // b", True),
]
EMPTY_TREE = "4b825dc642cb6eb9a060e54bf8d69288fbee4904"  # git's own id for a tree with no files


def selftest() -> int:
    bad = [f"{ext}: {a!r} vs {b!r} {'differ' if same else 'are equal'}"
           for ext, a, b, same in SELFTEST if (code_lines(a, ext) == code_lines(b, ext)) != same]
    this = "tools/verify/comment_only_diff.py"
    for what, argv, want in (("an unknown base", ["--base", "no-such-ref"], 2),
                             ("an unknown base with a file", ["--base", "no-such-ref", this], 2),
                             ("a file that is new since the base", ["--base", EMPTY_TREE, this], 1)):
        try:
            with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
                got = main(argv)
        except SystemExit as e:
            got = e.code
        if got != want:
            bad.append(f"{what}: exit {got}, want {want}")
    for b in bad:
        print("SELFTEST FAIL:", b)
    return 1 if bad else 0


def main(argv: list[str]) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", errors="backslashreplace")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("files", nargs="*")
    ap.add_argument("--base", default="HEAD")
    ap.add_argument("--selftest", action="store_true")
    a = ap.parse_args(argv)
    if a.selftest:
        failed = selftest()
        if not failed:
            print("selftest OK")
        return failed
    git("rev-parse", "--verify", a.base + "^{tree}")      # so that a failing `git show` below means "new file"
    files = [f.replace("\\", "/") for f in a.files] or changed_files(a.base)
    if not files:
        print("no changed source file to compare")
        return 0
    bad = 0
    for rel in files:
        path = os.path.join(ROOT, rel)
        old = subprocess.run(["git", "show", f"{a.base}:{rel}"], cwd=ROOT, capture_output=True).stdout
        if not os.path.exists(path):
            print(f"FAIL {rel}: deleted")
            bad += 1
            continue
        with open(path, "rb") as fh:
            new = fh.read()
        before = file_code(rel, old.decode("utf-8-sig", errors="replace"))
        after = file_code(rel, new.decode("utf-8-sig", errors="replace"))
        if before == after:
            print(f"ok   {rel}: comments only")
            continue
        bad += 1
        k = next((i for i, (x, y) in enumerate(zip(before, after)) if x != y), min(len(before), len(after)))
        print(f"FAIL {rel}: the code differs at code line {k + 1}")
        print(f"       before: {before[k] if k < len(before) else '(end of file)'}"[:240])
        print(f"       after:  {after[k] if k < len(after) else '(end of file)'}"[:240])
    print(f"{len(files) - bad} of {len(files)} file(s) comment-only")
    return 1 if bad else 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
