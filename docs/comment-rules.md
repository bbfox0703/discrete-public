# Writing code comments

Ported from the sibling repo UE5CEDumper (its `working-lessons.md` section 8), which measured the problem: a quarter of
its comment blocks were stale, and 69% of its in-repo `File.cpp:NNN` references pointed at a line that had moved. The
dominant cause is additive drift: a later commit adds a caller, a field, a wire key or an enum value, and the comment
that lists them, often in another file, is never opened. What rots is the comment that restates the code, and above all
the one that counts.

## The rules

1. **Say WHY, and state the invariant.** Do not restate what the next line visibly does. Default to no comment.
2. **Do not enumerate** callers, fields, keys, modules or states. State the rule instead ("every non-pipe caller wants a
   bounded scan"), or name the one symbol that owns the list.
3. **No uniqueness or role claims** ("the only caller", "used only by", "both X and Y") unless an assert or a test
   enforces them. They go stale the day a second caller appears.
4. **No plan wording in shipped code**: no phase number (`Phase 22a`, `Phase R0`), no "for now", no "in a later batch",
   no `TODO`. Open work lives in [plan.md](plan.md). An algorithm's own steps are "step 1" or a lowercase "phase 1".
5. **No line numbers into this repo.** Cite a function, a constant, a table row or a `[TAG]`: they move with the code. A
   line in another codebase (mono, libil2cpp, CE) is fine; name the version beside it.
6. **A number the code depends on becomes an assert** (`static_assert`, a `Count` sentinel). Otherwise reword so the
   comment does not count.
7. **No history.** No fix narrative, no "used to", no audit finding id (`A-M12`), no measurement, no bug cause: those are
   in [dev-log.md](dev-log.md). At most a `[TAG]` and the date it was fixed. A function's header says what the function
   does -- what it takes, returns and refuses, and the invariant it keeps -- never how it got there. A WHY that stays true
   while the code stands is rule 1; a WHY that only explains an old bug is history.
8. **C#: one `<summary>` per member.** A type or field inserted between a doc block and its member silently re-attaches
   the doc.
9. **English**, as everywhere in code.

## The checks

| Script | What it does |
|---|---|
| `tools/check_comment_refs.py` | Gate, must be clean: an in-repo `File.ext:NNN`; a `.md`, a `§` heading or a `[TAG]` that does not resolve; stacked `<summary>` blocks (rules 5, 7, 8). |
| `tools/check_comment_history.py` | Gate, a per-file ratchet over history, plan phases and caller claims (rules 3, 4, 7). A file's count may not grow, and a cut lowers the baseline (`--update`). `--list` shows the lines. |
| `tools/verify/comment_impact.py --staged` | Aid, not a gate: lists every comment elsewhere that names a symbol the diff touches. Starred blocks enumerate or claim uniqueness. Run it before committing a change that adds or removes a caller, a field, a wire key or an enum value (rule 2). |
| `tools/verify/comment_only_diff.py` | Proves a comment clean-up touched nothing but comments. |

The gates run in `tools/check_all.py`, which `build.cmd` runs on every build. **Boy-scout rule:** fix a stale comment you
read in a file you are already touching.
