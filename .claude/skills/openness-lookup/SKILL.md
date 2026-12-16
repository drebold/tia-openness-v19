---
name: openness-lookup
description: Checks whether TIA Portal Openness (Siemens.Engineering API) can do a given thing, by searching the Openness manual PDF, the XML API docs and the Openness DLLs themselves. Use this whenever someone asks "can Openness do X", "is there an API for X", "how would the MCP do X", before adding or changing a tia-openness MCP tool, or when an existing tool is missing a feature (move tags, rename, copy, import/export, set an attribute, read a property, compile, go online, etc.). Use it even if the user just asks whether a tool "could" be built for some TIA Portal operation; don't answer from memory, because the API changes between TIA versions.
---

# Openness lookup

Answers one question: **can TIA Portal Openness do this, and how?** The answer
has to come from evidence in this TIA version's docs and DLLs, not memory.
Openness changes a lot between versions (V19 has one monolithic `Siemens.Engineering.dll`;
V21 split it into modular assemblies, and e.g. `PlcTag.Name` is read-only in V19), so a
remembered method may not exist. This repo targets **V19**.

## Sources, and how far to trust each

| Source | What it is | Trust |
|---|---|---|
| Openness DLLs (`Inspect-Openness.ps1`) | The installed public API, via reflection | Ground truth for what exists and its exact signature |
| XML doc files next to the DLLs (`search_docs.py --source xml`) | One entry per public type/member, with a one-line summary | Complete list of members, searchable by meaning; summaries are terse |
| Manual PDF(s) (`search_docs.py --source pdf`) | Siemens' Openness manual: concepts, code samples, restrictions | Best for *how* and *caveats* |

The DLL folder is found automatically: `C:\Program Files\Siemens\Automation\Portal V19\PublicAPI\V19`
(V19 has no `net48` subfolder; the folder holds `Siemens.Engineering.dll`, `.Hmi.dll` and the matching `.xml`
docs). V19 is preferred over any newer TIA Portal installed side by side; a `...\V*\net48` layout (V21+) is
also recognised. Override with `TIA_OPENNESS_API_DIR`.

The full V19 manual is `TIAPortalOpenness_V19.pdf` in the repo root (not in git: it is Siemens'
document). Never read that file directly, it is 1200 pages; go through `search_docs.py`.

Each user supplies the PDF: download the Openness manual for V19 from Siemens and save it in the
repo root. The first search extracts its text into `cache/` (also not in git), which takes a few
seconds; later runs reuse it, and a new or changed PDF is picked up by itself.

If the script prints a NOTE that the PDF is missing, tell the user and ask them to add it.
Meanwhile the TIA installation's HTML help zip is the fallback:
`C:\Program Files\Siemens\Automation\Portal V19\Help\en-US\TIAPortalOpennessenUS.zip`. With no `*.pdf` in the repo
root (README.pdf is ignored), `search_docs.py --source pdf` searches that zip directly; one "page" is one help
topic, titled by its first line. To search a PDF instead, put it in the repo root or set `TIA_OPENNESS_PDF`
(file, folder or glob).

## Workflow

Scripts are in `scripts/` next to this file. Run them from any folder.

1. **Turn the request into Openness vocabulary.** Openness models everything as
   objects (`PlcTag`, `PlcTagTable`, `PlcBlock`, `Device`, `DeviceItem`),
   *compositions* (collections such as `PlcTagComposition`, which usually have
   `Create`, `Find`, `Import`, `CreateFrom`), *services* reached with
   `GetService<T>()` (types often end in `Provider`, `Service` or `Feature`),
   and *attributes* reached with `GetAttribute("Name")`. Pick 2–4 likely terms:
   the object name, the verb (`Move`, `Copy`, `Rename`, `Import`, `Export`,
   `Compile`, `Download`), and synonyms (`Relocate`, `Transfer`, `Assign`).

2. **Search the docs.** For a concept or how-to, start with the section index, the
   cheapest step, and read only the section you need:
   ```
   python scripts/search_docs.py --toc "tag table"
   python scripts/search_docs.py --section 5.6.17
   ```
   `--toc` matches section titles only and prints their page ranges; without a term
   it lists just the main sections (5.1 to 5.27 cover the API). If no title
   fits, search the full text (PDF and XML together):
   ```
   python scripts/search_docs.py "tag table" move
   python scripts/search_docs.py --source xml --names-only PlcTagComposition
   python scripts/search_docs.py --source pdf --all-terms transaction rollback
   python scripts/search_docs.py --pdf "<one pdf>" --page 81    # read a page in full
   ```
   Terms are case-insensitive substrings, so a dotted name like
   `PlcTagComposition.Import` works as one term, and short verbs hit inside
   other words ("move" matches "Remove"). Add `--word` to match only at word or
   CamelCase starts. Only the top 15 hits per source are shown; raise `--limit`
   if the member you expect isn't there. Quote a phrase. Search attribute and
   member names in their API form (`AutoNumber`, `CompileDate`), not as spaced
   English ("compile date"): the PDF tables and the XML use the API names.
   Use `--names-only` when summary text floods the XML results, and add a
   trailing dot (`PlcBlock.`) to get only that type's own members. When the
   body hits look promising, read the full page with `--page`, since snippets
   cut off code samples. PDF tables come out with cells broken across lines
   and often run over a page boundary, so read the next page too when a table
   stops mid-row.

   If you already know the type (`PlcBlock`, `PlcTag`, `DeviceItem`), skip
   straight to step 3's `-Type`, which is faster than searching for it.
   For block, DB and UDT attributes, the manual section on setting attributes of
   blocks, DBs and UDTs (`--toc attributes`) has a table of which attributes are readable and
   writable through the API.

3. **Confirm in the DLLs**, which is required before saying "available":
   ```
   powershell -NoProfile -File scripts/Inspect-Openness.ps1 -Type PlcTagComposition
   powershell -NoProfile -File scripts/Inspect-Openness.ps1 -Search 'Move|Copy' -Namespace Siemens.Engineering.SW
   ```
   `-Type` lists every public member with its signature (`-IncludeInherited` adds
   base-class members). Give several types at once (`-Type PlcTag,PlcTagComposition`)
   because each call reloads the DLLs. `-Search` is a regex over type and member names. It has
   to run in Windows PowerShell 5.1 (`powershell.exe`), because the DLLs target
   .NET Framework 4.8. Loading takes about 10 s.

4. **Look for indirect routes** when there's no direct method. Most "missing"
   features can be built from parts. Check these before saying "not available":
   - Export the object to SimaticML (`Export(FileInfo, ExportOptions)`) and
     `Import` it under the new parent. This is the usual way to move or
     duplicate tags, blocks and types. For a move, mind the order: names that
     are unique per PLC (tags, blocks, UDTs) clash if you import while the
     original exists, so export, then `Delete`, then import, and keep the
     exported file to re-import into the old place if the import throws.
   - Master copies: `CreateFrom(MasterCopy)` via the project library. The MCP's
     `move_device_to_folder` uses this route.
   - A service on the object: run `Inspect-Openness.ps1 -Search 'Provider|Service'
     -Namespace <ns>`.
   - Dynamic attributes and actions. `GetAttribute` / `SetAttribute` and
     `Invoke` reach things the typed API doesn't show, but their names exist
     only at runtime (`GetAttributeInfos()`, `GetInvocationInfos()`), so the DLL
     can't prove them. The manual's "Self-description support" section (`--toc self-description`) covers
     this. If the answer depends on one, say it needs a runtime check against
     an open project.

5. **Check whether the MCP already does it.** If the question is about this
   MCP, grep `C:\dev\TiaOpennessMcp_v19\Tools\*.cs` for the API calls you found, so
   you can say whether a tool already exists, a tool needs a new parameter, or
   the tool is new work.

## Answer format

Lead with a verdict, then the evidence. Keep it short; the user wants a
yes/no and the route, not a tour.

```
**Verdict:** Available | Possible with a workaround | Not available | Needs a runtime check

**How:** <the call sequence, e.g. PlcTag.Export -> PlcTagComposition.Import -> PlcTag.Delete>

**Evidence:**
- DLL: `PlcTagComposition.Import(FileInfo path, ImportOptions options)` [Siemens.Engineering.Step7]
- XML doc: "Simatic ML import of a Plc tag"
- PDF: section number, title and page, from `--toc` / `--section`

**Caveats:** <what could go wrong, what isn't proven, e.g. block references after delete/re-create>

**MCP status:** <existing tool / tool to extend / new tool>
```

Say "Not available" only after you've searched the DLLs with a few synonyms
and checked the indirect routes in step 4. Then list what you searched, so the
user can see the gap is real and not a missed keyword.
