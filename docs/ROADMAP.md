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
| 1 | Merge project file, project compare, 2-way semantic diff, read-only MCP | Changed-object list matches `Compare-NAVApplicationObject` |
| 2 | Deterministic 3-way merge, ID collision detection + renumbering, export, report, base-mismatch detection | Real add-on → customer merge with ≥ 80 % auto-merged |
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
- Known limits: element properties are not yet split (an element is one node);
  page ActionList and classic report SECTIONS stay inside their property/element.
  Both are planned for Phase 1 (semantic diff).
