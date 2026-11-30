# Roadmap — NAV merge workbench

Goal: one Windows app for **merge projects** on classic NAV / BC14 (C/AL) — merging an
add-on into a customer's customizations or the other way round — plus smaller
customizations, with an AI assistant that knows C/AL and the project's goal, and an
MCP server so external agents (Claude Code, Copilot) can use the same tools.

## Decisions

- **One app.** The WPF app stays the only UI. `NavObjectViewer.exe --mcp` runs the same
  tools headless over stdio; while the GUI runs, MCP clients attach to the open session
  and their edits arrive as pending change sets.
- **Deterministic merge first, AI proposes.** Every AI proposal must re-parse, encode to
  CP850 without loss, reference only existing symbols and is accepted per hunk by a human.
- **AI providers:** Claude (default) and Grok, both behind `Microsoft.Extensions.AI`.
  Keys in Windows Credential Manager. Cloud AI is opt-in per project; every call is logged.
- **finsql.exe** (NAV 2013–BC14) is used when present: export from DB, import + compile
  into a dev database (always confirmed), compile errors linked to code and fed back to AI.
- **Encoding:** CP850 is the default; writes reject characters CP850 cannot represent.
- Not built: a general-purpose editor, git integration, debugger, C/AL→AL conversion.

## Merge project (`*.navmerge`)

Sources with roles (Base / Side A / Side B), direction (add-on → customer or reverse),
the goal in plain text, rules (ID ranges, modification marker, Version List tag,
protected objects), finsql target, and every resolved decision so a rerun (e.g. next
add-on version) reapplies them. Add-on and customer are usually, **but not always**, on
the same CU — base mismatch is detected and a two-step merge is offered.

## Phases

| Phase | Content | Gate |
|---|---|---|
| **0** ✅ | .NET 10, compare hashes, lossless C/AL parser | Corpus round-trips byte-exact with no unparsed lines |
| **1** ✅ | Merge project file, project compare, 2-way semantic diff, read-only MCP | Changed-object list matches `Compare-NAVApplicationObject` — *open: NAV model tools not installed on the dev machine* |
| **2** ✅ | Deterministic 3-way merge, ID collision detection + renumbering, export, report, base-mismatch detection | Real add-on → customer merge with ≥ 80 % auto-merged — *open: needs a real base / add-on / customer triple* |
| 3 | finsql export / import / compile, errors linked to code | Merge result compiles on the dev database |
| 4 | AI: C/AL knowledge pack, chat panel with project goal, conflict proposals, live MCP | Every bad proposal rejected; faster than fixing conflicts by hand |
| 5 | Customize mode: multi-object change sets, inline AI edit, compile-error loop | Small customization from chat to compiled with review clicks only |
| 6 | Rerun on new add-on version, two-step merge for differing CUs | — |

## Phase 0 result

- `NavObjectViewer.Core.Model.CalParser` builds a lossless tree: sections → properties /
  elements (fields, keys, controls, data items, menu nodes, XMLport elements) / CODE
  members (global VAR, procedures with attributes, EVENT subscribers, documentation
  trigger); RDLDATA / WORDLAYOUT kept raw. Each node has a stable key for matching
  (field/control number, key field list, menu node GUID, `Name@Id`).
- `NavObject.ContentHash` (exact exported bytes) and `CompareHash` (ignores Date, Time,
  Modified, Version List, blank lines, trailing whitespace, line endings), computed in the
  indexing pass and cached (cache format v2).
- Corpus gate: set `NAVOBJ_CORPUS` to export files/folders (`;`-separated) and run the
  tests. Last run: 15,089 files, 26,657 objects, 844 MB — all byte-exact, no unparsed
  lines, all content hashes verified. Real exports never go into the repo.
- Known limits: properties inside an element (a field's CaptionML, a control's
  SourceExpr) are not split — a changed element is diffed line by line. Classic
  (pre-2013) report SECTIONS stay inside their data item element.

## Phase 1 result

- Parser: page `ActionList=ACTIONS` is split into one element per action; table fields
  carry their name.
- `ProjectComparer` (object level, via the hashes) and `SemanticDiff` (node level,
  matched by key; Date/Time/Modified ignored, Version List optional, reordered children
  detected) plus `LineDiff` (DiffPlex) for side-by-side and unified output.
- `MergeProject` (`*.navmerge`, JSON) and `Workspace` (open sources by alias).
- MCP: `NavObjectViewer.exe --mcp` hosts 10 read-only tools (`NavObjectViewer.Mcp`),
  verified end to end over stdio against a real CDO merge pair.
- UI: Compare window (main window → Compare, `--compare left right`, or open a
  `.navmerge`): status chips with counts, id/name/type filter, semantic change list,
  synchronized side-by-side diff with C/AL highlighting, real line numbers and F7
  navigation; dark and light theme.
- Not yet: editing the project's goal/rules in the UI (edit the JSON for now).

## Phase 2 result

- Engine (`NavObjectViewer.Core.Merge`): `ProjectMerger` decides per object via the hashes
  (Identical, FromTarget, FromOther, Inserted, Deleted) and runs `ObjectMerger` when both
  sides changed an object. Parts are matched by key; untouched and one-sided parts are
  copied as raw bytes, other-side additions are anchored after their predecessor, a
  reorder made by only one side is followed, renames follow the side that renamed, code
  bodies are merged line by line (`TextMerge3` on a Myers `LineDiffer`), documentation
  triggers keep both sides' entries. Every conflict keeps the target's version until decided.
- Conflicts: BothChanged (with hunk count and both-orders variants), ModifyDelete,
  BothInserted (element ID collision), ObjectIdCollision. Resolutions: take target / other,
  target-then-other, other-then-target, delete, manual text (strict CP850), renumber other
  (elements, or objects including pattern-based reference rewriting with change counts).
- Decisions are saved in the `.navmerge` file by conflict hash and replayed on reruns.
- Version Lists merge per product family; the project's version tag is applied where the
  other side's changes went in.
- Warnings: no base, differing standard versions in A and B (different CUs), new objects
  in the target's ID range, ID collisions.
- Output: combined or per-object `.txt` ("changed only" = what differs from the target
  database), HTML report, text summary. MCP: `merge_project`, `list_merge_objects`,
  `get_merge_conflicts` (read-only).
- UI: Merge window (main window → Merge, compare window → Merge, or open a `.navmerge`
  with sides A and B): warnings bar, outcome chips, object list with open-conflict count,
  per conflict "base → target" and "base → other" diffs, resolve bar, manual editor,
  F8 next conflict, save decisions, report, export.
- Verified: 68 unit tests; on 302 real changed objects merge(b,x,b)=x byte-exact,
  merge(b,b,x)≡x, merge(b,x,x)=x, all results parse; real 3-way runs (BRR, SWB pairs from
  the Merges folder) parse cleanly, BRR auto-merges 89 % of objects changed on both sides.
- Not verified yet: the 80 % gate on a real standard / add-on / customer triple, and the
  Alt+←/→ shortcuts (only the buttons were exercised by UI automation).
