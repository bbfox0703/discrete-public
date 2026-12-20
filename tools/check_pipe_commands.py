#!/usr/bin/env python3
"""Does the pipe command reference agree with the code that serves the commands?

    uv run python tools/check_pipe_commands.py

docs/pipe-protocol.md ships in every release package as the command reference for scripts, tools and AI agents that
talk to the pipe, so a command added, renamed or removed without its documentation is a broken release. Checked:

  * the Cmd* constants of dll/src/shared/MagicStrings.h and the constants of ui/UnityDumpUI.Core/PipeCommands.cs
    name the same command strings;
  * every one of them has a RegisterHandler(MagicStrings::Cmd...) in the DLL, and no handler is registered under a
    string literal;
  * every command has a `###` section in the document whose heading names it, and no section heading names a command
    that does not exist;
  * the document's Command index lists every command once, and each row links to that command's section;
  * every in-document link (#anchor) resolves, and no link is relative to the repository: the shipped copy stands
    alone;
  * the protocol version the handshake answers is the one the Versioning section states.
"""
from __future__ import annotations

import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
MAGIC = os.path.join(ROOT, "dll", "src", "shared", "MagicStrings.h")
CSHARP = os.path.join(ROOT, "ui", "UnityDumpUI.Core", "PipeCommands.cs")
DLL_SRC = os.path.join(ROOT, "dll", "src")
EXPORT_API = os.path.join(DLL_SRC, "shared", "ExportAPI.cpp")
DOC = os.path.join(ROOT, "docs", "pipe-protocol.md")

MAGIC_CMD = re.compile(r'inline\s+constexpr\s+const\s+char\*\s+(Cmd\w+)\s*=\s*"([^"]+)"\s*;', re.S)
CSHARP_CMD = re.compile(r'public\s+const\s+string\s+(\w+)\s*=\s*"([^"]+)"\s*;')
REGISTERED = re.compile(r"RegisterHandler\(\s*(?:Discrete::)?MagicStrings::(Cmd\w+)")
LITERAL_REGISTER = re.compile(r'RegisterHandler\(\s*"')
INDEX_ROW = re.compile(r"^\| \[`(\w+)`\]\(#([^)]+)\) \| (Both|Mono|IL2CPP) \| [^|]+ \|$")
LINK = re.compile(r"\]\(([^)\s]+)\)")
HANDSHAKE_PROTOCOL = re.compile(r'j\["protocol"\]\s*=\s*(\d+)\s*;')
DOC_PROTOCOL = re.compile(r"The current protocol version is \*\*(\d+)\*\*\.")


def read(path: str) -> str:
    with open(path, encoding="utf-8-sig") as f:
        return f.read()


def slug(heading: str) -> str:
    """GitHub's heading anchor, which the index links and the doc's own cross-references use."""
    s = re.sub(r"[`*]", "", heading).strip().lower()
    s = re.sub(r"[^\w\- ]", "", s)
    return s.replace(" ", "-")


def strip_fences(text: str) -> str:
    """Drop fenced code blocks: a `### ` or `](...)` inside a sample is not the document's own."""
    return re.sub(r"^```.*?^```[^\n]*$", "", text, flags=re.M | re.S)


def main() -> int:
    errors: list[str] = []

    magic = dict(MAGIC_CMD.findall(read(MAGIC)))
    commands = set(magic.values())
    if len(commands) != len(magic):
        errors.append("MagicStrings.h: two Cmd* constants share a command string")

    csharp = set(v for _, v in CSHARP_CMD.findall(read(CSHARP)))
    for c in sorted(commands - csharp):
        errors.append(f"PipeCommands.cs lacks {c!r} (MagicStrings.h has it)")
    for c in sorted(csharp - commands):
        errors.append(f"PipeCommands.cs has {c!r}, MagicStrings.h does not")

    registered: set[str] = set()
    for dirpath, _, files in os.walk(DLL_SRC):
        for name in files:
            if not name.endswith((".cpp", ".h")):
                continue
            path = os.path.join(dirpath, name)
            text = read(path)
            registered.update(REGISTERED.findall(text))
            if LITERAL_REGISTER.search(text):
                errors.append(f"{os.path.relpath(path, ROOT)}: a handler is registered under a string literal; "
                              "add a Cmd* constant to MagicStrings.h")
    for const in sorted(set(magic) - registered):
        errors.append(f"MagicStrings::{const} ({magic[const]!r}) has no RegisterHandler")
    for const in sorted(registered - set(magic)):
        errors.append(f"RegisterHandler names MagicStrings::{const}, which MagicStrings.h does not declare")

    doc = strip_fences(read(DOC))
    headings = re.findall(r"^#{1,6} (.+)$", doc, re.M)
    anchors = {slug(h) for h in headings}
    section_of: dict[str, str] = {}
    for h in re.findall(r"^### (.+)$", doc, re.M):
        for c in re.findall(r"`(\w+)`", h):
            if c not in commands:
                errors.append(f"pipe-protocol.md: section '### {h}' names {c!r}, which is not a command")
            elif c in section_of:
                errors.append(f"pipe-protocol.md: {c!r} has two sections")
            else:
                section_of[c] = slug(h)
    for c in sorted(commands - set(section_of)):
        errors.append(f"pipe-protocol.md: {c!r} has no '### `{c}`' section")

    index_part = re.search(r"^## Command index\n(.*?)(?=^## )", doc, re.M | re.S)
    if not index_part:
        errors.append("pipe-protocol.md: no '## Command index' section")
    else:
        listed: dict[str, int] = {}
        for line in index_part.group(1).splitlines():
            if not line.startswith("| [`"):
                continue
            m = INDEX_ROW.match(line)
            if not m:
                errors.append(f"pipe-protocol.md: index row not '| [`cmd`](#anchor) | Both|Mono|IL2CPP | purpose |': {line}")
                continue
            c, anchor = m.group(1), m.group(2)
            listed[c] = listed.get(c, 0) + 1
            if c not in commands:
                errors.append(f"pipe-protocol.md: the index lists {c!r}, which is not a command")
            elif section_of.get(c) and anchor != section_of[c]:
                errors.append(f"pipe-protocol.md: the index links {c!r} to #{anchor}, its section is #{section_of[c]}")
        for c in sorted(commands - set(listed)):
            errors.append(f"pipe-protocol.md: the Command index lacks {c!r}")
        for c, n in sorted(listed.items()):
            if n > 1:
                errors.append(f"pipe-protocol.md: the Command index lists {c!r} {n} times")

    for target in LINK.findall(doc):
        if target.startswith("#"):
            if target[1:] not in anchors:
                errors.append(f"pipe-protocol.md: link to {target}, no heading has that anchor")
        elif not re.match(r"^(https?|mailto):", target):
            errors.append(f"pipe-protocol.md: relative link ({target}) breaks in the release copy; use an absolute URL")

    code_version = HANDSHAKE_PROTOCOL.findall(read(EXPORT_API))
    doc_version = DOC_PROTOCOL.findall(doc)
    if len(code_version) != 1 or len(doc_version) != 1:
        errors.append("protocol version: expected one handshake j[\"protocol\"] and one "
                      "'The current protocol version is **N**.' line")
    elif code_version[0] != doc_version[0]:
        errors.append(f"pipe-protocol.md states protocol {doc_version[0]}, the handshake answers {code_version[0]}")

    for e in errors:
        print(e)
    print(f"{len(commands)} command(s), {len(errors)} problem(s)")
    return 1 if errors else 0


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.exit(main())
