#!/usr/bin/env python3
"""Does the audit control table agree with the findings, with the dev-log and with itself?

    uv run python tools/check_audit_control.py            # gate: exit 1 on any disagreement
    uv run python tools/check_audit_control.py --update   # rewrite the table's derived summary and finding states

docs/audit-2026-11-23-control.md is where a finding's status is kept; the findings document holds the analysis. The
state of a finding row is DERIVED, never typed: CLOSED when its verdict is VERIFIED or WONTFIX_OK, or when every
residual issue that names it is settled; OPEN otherwise. Checked:

  * every finding id of the findings document has one row, and no row names an id it does not hold;
  * verdicts and statuses come from the vocabularies below;
  * a PARTIAL / NOT_FIXED / REGRESSED finding is named by at least one residual row;
  * a residual row names findings that exist (or NEW), and a settled one says where: a FIXED row's id appears in
    dev-log.md (an archive counts), a WONTFIX / REFUTED row gives its reason;
  * the summary block is the one derived from the rows.
"""
from __future__ import annotations

import collections
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DOCS = os.path.join(ROOT, "docs")
CONTROL = os.path.join(DOCS, "audit-2026-11-23-control.md")
FINDINGS = os.path.join(DOCS, "audit-2026-11-23-findings.md")

VERDICTS = ("VERIFIED", "PARTIAL", "NOT_FIXED", "REGRESSED", "WONTFIX_OK")
NEEDS_RESIDUAL = ("PARTIAL", "NOT_FIXED", "REGRESSED")
STATUSES = ("OPEN", "FIXED", "WONTFIX", "REFUTED")
SEVERITIES = ("Critical", "High", "Medium", "Low")

FINDING_HEAD = re.compile(r"^\*\*([A-E]-[CHML]\d+) ·", re.M)
# | A-H1 | High | title | build | verdict | state |
FINDING_ROW = re.compile(r"^\| ([A-E]-[CHML]\d+) \| (\w+) \| (.*?) \| (.*?) \| (\w+) \| (\w*) \|$", re.M)
# | A-R1 | from | severity | title | status | where |
RESIDUAL_ROW = re.compile(r"^\| ([A-E]-R\d+) \| (.*?) \| (\w+) \| (.*?) \| (\w+) \| (.*?) \|$", re.M)
BEGIN, END = "<!-- derived: begin -->", "<!-- derived: end -->"


def read(path: str) -> str:
    with open(path, encoding="utf-8-sig") as fh:
        return fh.read().replace("\r\n", "\n")


def state_of(fid: str, verdict: str, residuals) -> str:
    if verdict not in NEEDS_RESIDUAL:
        return "CLOSED"
    mine = [r for r in residuals if fid in re.findall(r"[A-E]-[CHML]\d+", r[1])]
    return "CLOSED" if mine and all(r[4] != "OPEN" for r in mine) else "OPEN"


def summary(rows, residuals) -> str:
    verdicts = collections.Counter(r[4] for r in rows)
    states = collections.Counter(state_of(r[0], r[4], residuals) for r in rows)
    out = [f"- **Findings:** {len(rows)} — " + ", ".join(f"{verdicts[v]} {v}" for v in VERDICTS if verdicts[v])
           + f" · {states['CLOSED']} CLOSED, {states['OPEN']} OPEN"]
    status = collections.Counter(r[4] for r in residuals)
    out.append(f"- **Residual and new issues:** {len(residuals)}"
               + (" — " + ", ".join(f"{status[s]} {s}" for s in STATUSES if status[s]) if residuals else ""))
    opened = [r for r in residuals if r[4] == "OPEN"]
    sev = collections.Counter(r[2] for r in opened)
    out.append("- **Open by severity:** " + (", ".join(f"{sev[s]} {s}" for s in SEVERITIES if sev[s]) or "none"))
    return "\n".join(out)


def check(control: str, findings: str, devlog: str) -> list[str]:
    bad: list[str] = []
    ids = FINDING_HEAD.findall(findings)
    rows, residuals = FINDING_ROW.findall(control), RESIDUAL_ROW.findall(control)
    named = collections.Counter(r[0] for r in rows)
    if not ids or not rows:
        return [f"nothing to check: {len(ids)} finding(s) and {len(rows)} row(s) parsed"]
    bad += [f"{i}: no row" for i in ids if i not in named]
    bad += [f"{i}: a row for a finding the document does not hold" for i in named if i not in ids]
    bad += [f"{i}: {n} rows" for i, n in named.items() if n > 1]
    bad += [f"{i}: {n} residual rows" for i, n in collections.Counter(r[0] for r in residuals).items() if n > 1]
    loose = len(re.findall(r"^\| [A-E]-[CHMLR]\d+ \|", control, re.M)) - len(rows) - len(residuals)
    if loose:
        bad.append(f"{loose} row(s) start with an id and do not have a table's columns")
    for fid, sev, _, _, verdict, state in rows:
        if sev not in SEVERITIES or verdict not in VERDICTS:
            bad.append(f"{fid}: severity {sev!r} / verdict {verdict!r} is not in the vocabulary")
        if state != state_of(fid, verdict, residuals):
            bad.append(f"{fid}: state {state!r}, derived {state_of(fid, verdict, residuals)!r} (--update)")
        if verdict in NEEDS_RESIDUAL and not any(fid in r[1] for r in residuals):
            bad.append(f"{fid}: {verdict} and no residual row names it")
    for rid, source, sev, _, status, where in residuals:
        if sev not in SEVERITIES or status not in STATUSES:
            bad.append(f"{rid}: severity {sev!r} / status {status!r} is not in the vocabulary")
        bad += [f"{rid}: names {f}, which the findings do not hold"
                for f in re.findall(r"[A-E]-[CHML]\d+", source) if f not in ids]
        if status == "FIXED" and not re.search(rf"\b{rid}\b", devlog):
            bad.append(f"{rid}: FIXED, and no dev-log entry names it")
        if status in ("WONTFIX", "REFUTED") and len(where.strip()) < 10:
            bad.append(f"{rid}: {status} without a reason")
    if BEGIN not in control or END not in control:
        bad.append("no derived summary block")
    elif control.split(BEGIN)[1].split(END)[0].strip() != summary(rows, residuals):
        bad.append("the summary is not the derived one (--update)")
    return bad


def update(control: str) -> str:
    rows, residuals = FINDING_ROW.findall(control), RESIDUAL_ROW.findall(control)
    states = {r[0]: state_of(r[0], r[4], residuals) for r in rows}
    control = FINDING_ROW.sub(lambda m: f"| {m[1]} | {m[2]} | {m[3]} | {m[4]} | {m[5]} | {states[m[1]]} |", control)
    head, rest = control.split(BEGIN)
    return head + BEGIN + "\n" + summary(rows, residuals) + "\n" + END + rest.split(END)[1]


def selftest() -> list[str]:
    findings = "**A-H1 · x**\n**A-L2 · y**\n"
    ctl = update(f"{BEGIN}\n{END}\n| A-H1 | High | x | 1 | PARTIAL |  |\n| A-L2 | Low | y | 1 | VERIFIED |  |\n"
                 "| A-R1 | A-H1 | Low | z | OPEN |  |\n")
    cases = [(ctl, "", 0), (ctl.replace("| OPEN |  |", "| FIXED |  |"), "", 3),
             (update(ctl.replace("| OPEN |  |", "| FIXED | b2 |")), "A-R1 fixed", 0),
             (ctl.replace("| A-R1 |", "| A-R01x |"), "", 2), (ctl.replace("A-L2", "A-L3"), "", 2)]
    return [f"case {n}: {check(c, findings, d)}" for n, (c, d, want) in enumerate(cases)
            if len(check(c, findings, d)) != want]


def main() -> int:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    bad = selftest()
    if bad:
        print("CHECK FAILED: the checker's own controls failed:")
        print("\n".join("    " + b for b in bad))
        return 2
    control = read(CONTROL)
    if "--update" in sys.argv:
        control = update(control)
        with open(CONTROL, "w", encoding="utf-8", newline="\n") as fh:
            fh.write(control)
    logs = [os.path.join(DOCS, "dev-log.md")]
    archive = os.path.join(DOCS, "archive")
    logs += [os.path.join(archive, f) for f in os.listdir(archive) if f.startswith("dev-log-")]
    bad = check(control, read(FINDINGS), "\n".join(read(f) for f in logs))
    if bad:
        print(f"CHECK FAILED: {len(bad)} disagreement(s) in {os.path.relpath(CONTROL, ROOT)}")
        print("\n".join("    " + b for b in bad))
        return 1
    print("CHECK OK: the control table covers every finding and its summary is the derived one")
    return 0


if __name__ == "__main__":
    sys.exit(main())
