# NAV Object Viewer & Exporter

A Prism-for-C/AL–style desktop tool for **browsing, filtering, searching, and
re-exporting** objects from classic Dynamics NAV / C/SIDE text exports — including
very large files (the reference export is 243 MB / 7,643 objects). Unlike Prism, it
**exports the objects you select**, either as one combined file or as many small
per-object files that re-import into C/SIDE byte-for-byte.

## Highlights

- **Handles huge exports** — the file is indexed by byte offset in a single streaming
  pass (243 MB in ~0.6 s); object text is read on demand, never all at once.
- **CP850-aware** — classic C/SIDE exports are OEM codepage 850, not UTF-8. Text is
  decoded as CP850 for display; exports copy the **original bytes verbatim** for a
  guaranteed round-trip.
- **Filter** by object type, ID range (e.g. custom range ≥ 50000), name (substring or
  `*`/`?` wildcards), version list, and the Modified flag.
- **View** a selected object with C/AL syntax highlighting (read-only).
- **Full-text search** inside object bodies (case-insensitive / regex), scoped to
  all / the current filter / the custom range. Results are **uncapped and summarized
  per object** (a tree of "which objects match, and how many times"); expand an object
  to load its matching lines on demand and double-click a line to jump to it.
- **Content-based grid filter** — "Filter list to matches" narrows the object list on
  the left to just the objects a search found, so you can then select/export them.
- **Export** ticked objects as a single combined `.txt`, or one `<Prefix><Id>.txt`
  per object (`COD80040.txt`, `TAB50000.txt`, …) grouped into per-type subfolders.
- **Binary `.fob` files** (NAV 2013+) — opened like text exports. Each object shows its
  properties and the C/AL code of every trigger and function. The code is decoded from the
  runtime metadata stored in the `.fob`. Objects can be exported as text for reading and
  diffing.
- Robust to the real data's quirks, e.g. the bracketed header
  `OBJECT [Report 50014 … ]` (flagged with ⚠ in the grid).
- **Compare** two exports (files or folders) object by object — Changed / Only left /
  Only right / Metadata only / Identical — with a **semantic diff** per object: which
  fields, controls, actions, procedures and properties were added, removed or changed,
  shown side by side (F7 / Shift+F7 jump between differences).
- **Merge projects** (`*.navmerge`): base / A / B sources (e.g. standard NAV, add-on,
  customer database), the merge goal, direction and rules in one file.
- **Three-way merge** of a merge project (e.g. add-on into the customer database):
  automatic merge of non-overlapping changes down to single code lines, conflicts with
  "base → each side" diffs and one-click resolutions, ID collision renumbering, Version
  List merge, decisions saved for reruns, export of the importable result plus an HTML
  report.
- **Works over remote desktop**: exports may be partial; objects the merge cannot decide
  are listed as an export request with Object Designer filters, supplementary exports are
  added to a source, and a pre-import check replaces the compile you cannot run.
- **AI assistant** (Claude or Grok, opt-in per project): a chat panel that knows C/AL, the
  project goal and the merge, reads the exports through the same tools as the MCP server, and
  conflict proposals that must pass deterministic checks (parses, CP850, BEGIN/END, no
  duplicate declarations, no invented names or objects) before you can accept them. Keys live
  in the Windows Credential Manager; every call is logged locally without code.
- **Customize mode** for smaller customizations: change sets across several objects, checked on
  every edit (including unknown variables, fields and procedures on the changed lines), a diff to the
  customer database, inline AI edit (Ctrl+K), templates for new objects with free IDs, export of the
  accepted changes and a compile-error loop — through finsql into a development database when one is
  available, or by pasting the C/SIDE error text.
- **MCP server** in the same exe, so Claude Code, Copilot and other agents can read and
  compare huge exports without loading them (see below).

## Project layout

```
src/NavObjectViewer.Core/   parser + exporter + search (no UI, unit-tested)
  Models/                   NavObject, NavObjectType
  Services/                 ObjectIndexer, ObjectReader, ObjectExporter,
                            FullTextSearch, IndexCache, ObjectHasher, Encodings (CP850),
                            FobReader / FobText (.fob support)
  Model/                    CalParser: lossless C/AL tree (sections, fields,
                            controls, actions, procedures ...) for diff and merge
  Compare/                  ProjectComparer, SemanticDiff, LineDiff
  Projects/                 MergeProject (*.navmerge), Workspace (open sources)
  Merge/                    ProjectMerger, ObjectMerger, TextMerge3, Renumber, MergeOutput
  Customize/                ChangeSession, ChangeCheck, SymbolCheck, FinSql, Templates
src/NavObjectViewer.Mcp/    MCP tools, stdio host, live pipe host (no UI)
src/NavObjectViewer.Ai/     Claude / Grok clients, C/AL knowledge pack, chat session,
                            conflict proposer, inline editor, key store, call log (no UI)
src/NavObjectViewer/        WPF app (MVVM), AvalonEdit viewer, compare / merge / customize windows
tests/NavObjectViewer.Tests xUnit tests (parser, compare, merge, customize, MCP tools, .fob, ...)
```

## Requirements

- Windows, .NET 10 SDK (to build). The published single-file exe is self-contained
  and needs no runtime installed.

## Run

Prebuilt self-contained executable:

```
src\NavObjectViewer\bin\Release\net10.0-windows\win-x64\publish\NavObjectViewer.exe
```

Then **Open File…** (your combined `.txt`) or **Open Folder…** (a folder of `.txt`
exports), filter/search, tick objects, and **Export selected…**.

You can also open things directly:

```
NavObjectViewer.exe "path\to\export.txt"
NavObjectViewer.exe --compare "path\to\old.txt" "path\to\new.txt"
NavObjectViewer.exe "path\to\project.navmerge"
```

### MCP server

The same exe runs as an MCP server over stdio (read-only apart from adding exports and storing proposals in the project file):

```
NavObjectViewer.exe --mcp [--project "C:\merges\x.navmerge"] [--open "C:\exports\base.txt=base"]...
```

Register it with Claude Code:

```
claude mcp add navobj -- "C:\path\to\NavObjectViewer.exe" --mcp
```

Tools: `open_export`, `open_merge_project`, `list_sources`, `list_objects`,
`get_object_outline`, `get_object_text` (by part, e.g. `["CODE","PostLines@12"]`),
`get_procedure`, `search_code`, `compare_sources`, `diff_object`, `merge_project`,
`list_merge_objects`, `get_merge_conflicts`, `get_export_requests`, `add_export`,
`check_import`, `propose_resolution` (stores a checked proposal the user accepts in the
app). Output is paged and
windowed so a 243 MB export never lands in the model's context.

Customize projects add `get_changes`, `get_change`, `edit_object`, `replace_part`, `insert_part`,
`create_object`, `revert_change`, `get_free_ids`, `check_changes` and `get_compile_errors`. Edits become
pending, checked changes the user reviews in the app; the source `work` shows objects with their changes.

When the app is running, `--mcp` attaches to it over a named pipe (current user only): agents work on the
project open in the window and every edit shows up there at once. `--project` / `--open` / `--no-attach`
run a separate server instead; `--attach` requires the running app (exit code 3 otherwise).

## Build / test / package

```powershell
dotnet build  NavObjectViewer.sln -c Release
dotnet test   tests/NavObjectViewer.Tests
dotnet publish src/NavObjectViewer/NavObjectViewer.csproj -c Release -r win-x64 `
  --self-contained true -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
```

## Notes

- **`.fob` limits:** the compiled object BLOB is an undocumented binary format. Text from a
  `.fob` therefore covers the object properties, triggers and functions (signatures and
  code). It does not include variable declarations, IDs, fields, controls or other
  properties, so it **cannot be imported into C/SIDE**.
- **No `.fob` writing:** a `.fob` carries a 16-byte checksum that C/SIDE verifies on import
  and that cannot be reproduced outside C/SIDE, so new `.fob` files must be exported from
  C/SIDE (Object Designer or `finsql.exe command=exportobjects`).

- The first index of a file is cached under
  `%LOCALAPPDATA%\NavObjectViewer\cache`, keyed by size + last-write time, so
  re-opening an unchanged file is instant.
- The source file is opened read-only and never modified.
- Very large objects (e.g. a Report's multi-MB RDLDATA base64) are shown without
  syntax highlighting and with word-wrap on, so the viewer never hangs on them.
- Any unexpected error is logged to `%LOCALAPPDATA%\NavObjectViewer\logs\error.log`
  and shown in a dialog rather than crashing the app.
- Roadmap (merge projects, MCP server, AI assistant): see `docs/ROADMAP.md`.
- Parser round-trip against real exports: set `NAVOBJ_CORPUS` to export files or
  folders (`;`-separated) and run the tests. Real exports never go into the repo.
- finsql compile loop test: set `NAVOBJ_FINSQL_DB` to `server|database` of a **throwaway** development
  database (objects 50995 are imported and compiled there).
- Not yet implemented: cross-references / find-usages / table relationship navigation,
  and a UTF-8 re-encode export option.
