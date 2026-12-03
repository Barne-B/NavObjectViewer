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
- **No database access assumed.** Customer systems are mostly reachable only by TeamViewer or
  remote desktop. The app works with the exports the user provides; when something is missing
  it (and the AI) asks for exactly those objects with ready-to-paste Object Designer filters.
  finsql.exe is an optional extra for local dev databases, not a requirement.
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
| **3** ✅ | Remote workflow: partial exports, export requests, supplementary exports, pre-import check (finsql only optional, later) | No silent "deleted" for objects that were just not exported; result passes the pre-import check |
| **4** ✅ | AI: C/AL knowledge pack, chat panel with project goal, checked conflict proposals (live MCP attach moved to 5) | Every bad proposal rejected; faster than fixing conflicts by hand — *open: needs a real API key run* |
| **5** ✅ | Customize mode: multi-object change sets, inline AI edit, compile-error loop, live MCP attach | Small customization from chat to compiled with review clicks only — *verified with a fake chat client and a real finsql compile; open: a real API key run* |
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

## Phase 3 result (remote workflow)

- Sources are **complete** (whole database: missing = deleted) or **partial** (default:
  missing = not exported). In partial exports objects nobody changed drop out; objects the
  merge cannot decide safely become **Needs export** with a reason, e.g. "changed by A, not
  in the export of B", "standard object changed by A, missing in the base export".
- **Export requests** per source: compressed Object Designer ID filters per type
  (`5|21|41..43`), optional finsql lines, the reason per object.
- **Supplementary exports**: several files per role (`AdditionalPaths`, later files win);
  "Add export" in the merge window, drag & drop of a `.txt`, or MCP `add_export`.
- **Pre-import check** instead of a compile: open conflicts, missing exports, parse errors,
  duplicate objects, BEGIN/CASE/END balance (0 false alarms on 58,549 real code blocks),
  references to objects in no export; plus import / compile / delete steps with ID filters
  for exactly the changed objects. Also part of the HTML report.
- **MCP**: `get_export_requests`, `add_export`, `check_import`. The server instructions tell
  the AI never to guess missing objects but to ask the user for an export.
- **UI**: project settings dialog (goal, direction, sources incl. complete/partial, rules),
  "Needs export" chip and banner with the export request, add-export dialog, import check.
  Icon buttons now carry accessible names.
- Verified on a real case: BRR with half of the customer objects removed → exactly those 42
  objects are requested from B; everything else merges as before.

## Phase 4 result (AI)

- New project `NavObjectViewer.Ai` (no UI): Claude through the official Anthropic SDK and Grok through the
  OpenAI SDK (xAI endpoint), both as `Microsoft.Extensions.AI` chat clients. Default model `claude-opus-5-5`,
  effort `high`; Claude runs on the beta surface with the SDK's refusal fallback to `claude-opus-4-8`.
- **Keys** in the Windows Credential Manager (`NavObjectViewer/Claude`, `NavObjectViewer/Grok`), settings in
  `%LOCALAPPDATA%\NavObjectViewer\ai.json`. **Opt-in per project** (`AiEnabled` in the `.navmerge`).
- **Call log**: every request as one JSON line in `%LOCALAPPDATA%\NavObjectViewer\ai-log` (time, provider,
  model, purpose, project, tokens, duration, error — no prompt or code).
- **C/AL knowledge pack** (embedded `Knowledge/cal.md`): export format, CP850, sections, code syntax, Version
  List, markers, three-way merge rules (OptionString order, renumbering, modify/delete), the no-database
  workflow. Sent as the cached first part of the system prompt; the project context follows.
- **Proposal check** (`Core/Merge/ProposalCheck`, deterministic, also used for MCP and for manual choices):
  the merged object must parse; CP850 must store the text; BEGIN/CASE/END stay balanced; no name or @id
  declared twice in a scope; no new structural part (glued procedures, duplicated elements); Manual text
  may only use names that occur in some version of the object or are C/AL; objects referenced by number
  must be in an export. Lines a side added but the proposal drops are a warning.
  Verified: 0 false duplicate reports on 208,621 real declaration blocks; taking either side of all 28 real
  BRR/SWB conflicts always passes; 15 of 28 "target, then other" glues are rejected, each for a real
  reason (duplicate declarations, unbalanced blocks, duplicated actions).
- **Conflict proposer**: one structured-output request with base/target/other, the deterministic candidate
  and the global variables; a rejected proposal goes back once with the failed checks. Valid proposals are
  stored in the project (`Proposals`) and reattached on reruns; nothing is applied without a click.
- **Chat**: the MCP tools in process (read tools + `propose_resolution`; opening, merging and adding
  exports stay with the user), the current selection as context, streamed answers, tool calls shown.
- **MCP**: `propose_resolution` — external agents store checked proposals the user accepts in the app.
- **UI**: AI toggle and assistant panel (Ctrl+I), "✦ Propose" in the resolve bar (Ctrl+P), proposal card
  with confidence, explanation, check results, Accept / Edit first / Show result diff / Reject; AI settings
  dialog; "Use cloud AI" in the project settings; friendly provider errors.
- Verified: 100 unit tests (fake chat client for proposer retry, chat tool loop, call log); MCP end to end
  on the real BRR project; the real Anthropic endpoint reached with an invalid key (401 shown and logged).
- Not verified yet: a real conversation and proposals with a valid Claude or Grok key; the gate "faster
  than fixing conflicts by hand". Live MCP attach to the running GUI moves to Phase 5 (change sets).

## Phase 5 result (customize mode)

- **Customize projects** (`Kind = Customize` in the `.navmerge`): the customer database export, the goal, the
  rules (ID range, Version List tag), optional AI opt-in and an optional finsql target. "Customize" on the
  start screen; the project settings dialog can test the finsql connection (exports Table 3).
- **Change sets** (`Core/Customize/ChangeSession`): one change per object holding the whole object text,
  Pending / Accepted, an edit history (who, when, why) and the accepted text. Every edit reruns the checks
  for all changes, because one change can break another (a field removed that a codeunit uses).
- **Checks** (`ChangeCheck`, `SymbolCheck`): parses, CP850, BEGIN/END balance, duplicate names and @ids,
  ID range and Version List rules, objects referenced by number must exist in an export or the change set,
  and a symbol check of the **changed lines only**: unknown variables, fields of `Record n` receivers and
  procedures of `Codeunit n` receivers (WITH, arrays, request page tables). What cannot be verified because
  the table is not exported is a warning, never an error. Verified: 0 errors on 5,164 real objects.
- **Window**: change list, database objects with filter, editor with Ctrl+S / revert, side-by-side diff to the
  database version (Ctrl+D), checks and history, Accept / Accept anyway / Reject / Revert / Accept all valid,
  new object from templates with the next free ID, export of accepted changes (combined file + import steps).
- **Inline AI edit** (Ctrl+K): select lines, describe the change, the model returns only the replacement;
  the result is checked against the whole object and sent back once with the failed checks. Nothing is
  stored until the user applies it.
- **Compile-error loop**: with finsql, "Compile" imports the accepted changes into the development database
  (`synchronizeschemachanges=no`, no NAV server needed) and compiles them; without it, "Paste C/SIDE error"
  reads the error dialog text. Errors are mapped to the lines of the change; "Fix with AI" sends them to
  the chat. Verified against a real NAV 2018 database: a type error the checks cannot see is reported by
  finsql, fixed, and the second compile is clean.
- **AI chat** in the customize window with customize tools (no revert); edits land as pending, checked
  changes marked "AI chat". The gate test drives chat → two changes → accept all → export with a fake client.
- **MCP**: `get_changes`, `get_change`, `edit_object`, `replace_part`, `insert_part`, `create_object`,
  `revert_change`, `get_free_ids`, `check_changes`, `get_compile_errors`; the `work` source shows objects
  with their pending changes.
- **Live attach**: the running app serves MCP on a per-user named pipe (`NavObjectViewer.Mcp.{user}.{session}`,
  current user only). `--mcp` relays stdio to it when the app runs, so external agents edit the open project
  and the window updates at once; opening or adding exports stays with the user while the app owns the project.
  `--attach` forces relaying (exit 3 when the app is not running), `--no-attach`, `--project` or `--open` run standalone.
- Verified: 143 unit tests, Release build with 0 warnings, MCP standalone and attached to the running window,
  UI automation screenshots of the customize window and diff.
- Not verified yet: a real chat and inline edit with a valid Claude or Grok key.
