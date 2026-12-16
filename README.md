# TIA Portal Openness MCP Server

An MCP (Model Context Protocol) server that gives Claude Code live, direct read/write access
to a running **TIA Portal V19** project via the Siemens Openness API. It runs TIA Portal in
normal **visible UI mode**, so you can watch every action — opening the project, adding
hardware, writing blocks, building tag tables — happen live in the TIA Portal window as
Claude works.

This is not a generic "run arbitrary Openness code" bridge. Every capability is a specific,
named tool with a narrow purpose, so at any point you can see exactly what Claude is able to
do to your project and what it isn't.

---

## 1. What it can do

| Category | Tool | Description |
|---|---|---|
| **Project** | `open_project` | Opens a `.apXX` project file from disk. Reuses an already-open project if the path matches. |
| | `attach_project` | Attaches to whatever project TIA Portal already has open in the UI — no path needed. Preferred day-to-day entry point. |
| | `save_project` | Saves the project to disk. |
| | `save_project_as` | Saves the project into another folder (Openness SaveAs). The argument is a folder; TIA keeps the project name. |
| | `project_info` | Reads the open project's name, file path, unsaved-changes flag, version and last-modified time. Use it to confirm which project is open. |
| | `close_project` | Closes the project without closing TIA Portal itself. |
| **Blocks (program logic)** | `list_blocks` | Lists all program blocks (OBs, FBs, FCs, DBs) recursively through subfolders, with their programming language (LAD/FBD/SCL/DB). |
| | `export_block_xml` | Exports a block as TIA Portal interchange XML — the structural source used both to read existing logic (e.g. to translate LAD/FBD into SCL) and as a template for building new DBs. |
| | `create_scl_block` | Creates a new block from SCL source, via the same "external source" import mechanism the TIA Portal UI uses. Optional `folder` (e.g. `Motors/Cabinet1`) places the block in a program block folder, creating missing levels. Refuses to overwrite an existing block, so it never destroys logic that's already there. |
| | `import_block_xml` | Imports any block (most commonly a GlobalDB) from a hand- or Claude-written interchange XML file on disk. Optional `folder` (e.g. `Motors/Cabinet1`) imports it into a program block folder, creating missing levels. Overwrites if the block already exists. |
| | `compile_block` | Compiles a single block and returns the compiler's state, counts and every message with its path. |
| | `compile_software` | Compiles a PLC's software (incremental) and returns state, counts and all messages. |
| | `compile_hardware` | Compiles a device's hardware, or one device item's hardware (`itemName`/`itemPath`). |
| | `compile_plc` | Compiles a whole PLC device, hardware and software. |
| | `compile_folder` | Compiles a block folder (or, with `types=true`, a PLC data type folder), subfolders included. |
| | `compile_project` | Compiles every compilable device in the project, one summary per device. |
| | `export_block_as_scl` | Exports a LAD or FBD block and converts it to SCL inside the server, without the XML entering the conversation. Returns the SCL and a list of anything unsupported. With `createAs`, creates the SCL as a new block, compiles it, and returns the messages. |
| | `rename_block` | Renames an OB, FB, FC or DB. TIA rejects invalid or taken names. |
| | `delete_block` | Deletes an OB, FB, FC or DB. `confirmName` must equal `blockName`. Use it to remove a LAD or FBD block after its SCL replacement compiles. |
| | `delete_external_source` | Deletes an external source file (an SCL file added by `create_scl_block` or `export_block_as_scl` with `createAs`). Deleting a block leaves its source behind, so use this to clean up. `confirmName` must equal `sourceName`. |
| **Hardware configuration** | `find_hardware_catalog` | Searches the TIA Portal hardware catalog by order number or free text and returns the exact `TypeIdentifier` string the add/plug tools need. Use this instead of guessing version suffixes — they almost never match by guesswork. |
| | `add_hardware` | Adds a new top-level device (CPU, ET200 head, HMI panel, PROFINET drive, etc.) to the project by catalog type identifier. `deviceName` is the station; `deviceItemName` is its head item (the IM or COM800 head inside the Rack/Rail). Calling it again for an existing station reports the station and creates nothing, so a retry after a timeout is safe. |
| | `add_module` | Plugs a module (I/O card, CM, CP, etc.) into an existing device's rack/rail at a given slot number. Pass `containerName` to plug into a named container (e.g. `Rack_1` or a COM800 breaker). Pass `version` as `V4.1` to replace the type's version and align the head and COM060 items to it; the result lists the versions afterwards. |
| | `rename_device` | Renames a device (station). Optional `newHeadItemName` renames its head item. Head is set first, station name last, because on a COM800 renaming the head also renames the station. |
| | `device_item_info` | Lists an item's attributes and children. Select the item by `itemName`, by `itemPath` (e.g. `Rail/ak1.1-k723/ak1.1-k723`), or by `positionNumber`. Use a path or slot when several items share a name. |
| | `change_device_type` | "Change device": swaps an item (the head/CPU by default) to another `typeIdentifier`, or only its firmware with `version`. `alignDevice` also brings the head and COM060 to that version. No pre-check exists in Openness, so check settings with `device_item_info` and `list_io_systems` afterwards. |
| | `delete_device_items` | Deletes items matching a name and slot, with an `expectedCount` safety check. Without `containerName` it searches the whole device recursively, including breakers inside the `Rail` and their sub-items. With `containerName` it searches that container's whole subtree. |
| | `create_folder` | Creates a project-tree folder for devices, e.g. `ak1.3`. Nested paths such as `Cabinets/ak1.3` are created level by level. |
| | `move_device_to_folder` | Moves a device into a folder. Openness has no direct move, so it copies, compares item counts, then deletes the original and renames the copy. Run `list_io_systems` afterwards for IO devices. |
| | `copy_device` | Copies a station with its head, modules, breakers and interface settings through the project library. Optional `folderPath` and `newHeadItemName`. The IO-system assignment is not copied. |
| | `interface_attribute` | Reads or writes a network interface attribute. Omit `attributeName` to list every interface attribute, plus its IO connector and IO controller attributes. |
| | `list_hardware` | Lists the full device tree — device items, slot numbers, type identifiers, plugged state, and I/O addresses — for one device or the whole project, including devices organized into project-tree folders (shown as `FolderPath/DeviceName`). The main diagnostic tool when something doesn't plug where expected. |
| | `set_io_address` | Sets the start byte address of a module's Input or Output address range, e.g. to make a DI module start at `%I0.0` instead of whatever TIA auto-assigned. |
| **PROFINET IO** | `list_io_systems` | Lists each IO controller's IO system (name, number, subnet, connected devices) and which IO system each IO device is assigned to. Run before and after changing assignments. |
| | `set_io_controller` | Assigns one or more IO devices (comma-separated names) to a given controller's IO system: detaches from the old one, moves the device onto the controller's subnet if needed (re-applying its IP), connects it. Creates the IO system if the controller has none. Per-device OK/ERROR result. |
| | `set_node_address` | Sets the IP address and subnet mask of a device's network interface (e.g. give a new PLC an address in the existing network before moving IO devices to it). For R/H systems pass `PLC_1/PROFINET interface_1`-style interface names. |
| | `assign_redundant_io_controller` | For S7-1500 R/H systems: assigns the IO devices to the second CPU as well (creates its IO system, connects each device's second IO connector). TIA requires every device to be assigned to both CPUs. |
| | `move_io_devices` | Moves *all* devices from one IO controller to another in one call — the main step when replacing a PLC. |
| **PLC tags** | `create_tag_table` | Creates a new, empty PLC tag table. |
| | `add_tags_bulk` | Creates many tags at once in an existing table from a simple pipe-delimited text format (`Name\|DataType\|LogicalAddress\|Comment`), one line per tag. Returns per-line success/failure so a single bad row doesn't abort the whole batch. |
| | `edit_tags` | Edits existing tags in bulk: rename, comment (editing language or a given culture), data type, address and HMI flags. One line per tag with only the fields to change, e.g. `Motor1_Run \| name=M1_Run \| comment=Runs motor 1`. Searches every tag table unless one is given. Returns per-tag applied/failed fields. |
| **Version control (VCI)** | `vci_list` | Lists the Version Control Interface structure: user groups, workspaces (root folder, language) and each workspace's mappings (relative file path → linked project object). Read-only. |
| | `vci_status` | Reads each mapping's sync state: `Equal`, `Unequal` (with which side changed: `ProjectObjectChanged` / `WorkspaceFileChanged`), `WorkspaceFileMissing` or `Unknown`. Lists only differences unless `includeEqual`. `refresh` recalculates mappings that are `Unknown`. TIA compares each mapping separately (about 0.6 s each here, seconds for big blocks), so `timeBudgetSeconds` (default 40) stops the scan and reports how many mappings were read. |
| | `vci_create_workspace` | Creates a workspace for a root folder on disk, optionally with a language and inside a (nested) user group. The root folder itself is not created. |
| | `vci_map_objects` | Maps blocks, tag tables or PLC data types (by name, or `*`) to files in a workspace. File paths mirror the project folder tree (`\Folder\Name.xml`). Objects already mapped are skipped. |
| | `vci_sync` | Syncs mappings in one direction (`ProjectToWorkspace` or `WorkspaceToProject`), applying only the ones that differ, in place, so the mapping is kept (unlike export/import). Skips mappings where the other side has the change unless `force`. `dryRun` and a path filter (`pathContains`) are available. An unfiltered call checks every mapping one by one and stops at `timeBudgetSeconds` (default 40), so use `pathContains` for large workspaces; `refresh` (recalculate `Unknown` mappings) defaults to on only with `pathContains`. An inconsistent block cannot be exported, so compile it first; after `WorkspaceToProject` the changed blocks need a compile. |
| | `vci_delete` | Removes one mapping, or a whole workspace, from the project. Files on disk and project objects are left alone. |

**VCI guard.** Replacing a block or tag table breaks its VCI mapping. `import_block_xml`, `import_tag_table_xml`
(with `overwrite`), `rename_tag_table`, `rename_tag_table_folder` and `edit_tags` (renames, which also re-import the
blocks that use the tag) therefore refuse objects that are mapped in a VCI workspace and return `BLOCKED`, unless
`allowBreakVci=true` is passed. The server also tells every client (MCP server instructions) to edit the mapped file
and use `vci_sync` instead. Unmapped objects behave as before, except that when the project has VCI workspaces and a
block is in none of them, `export_block_xml`, `export_block_as_scl` and `import_block_xml` add a `NOTE` telling the
caller to ask the user whether to add the block (`vci_map_objects`) before changing it. The note never blocks the tool.

**Project-tree device folders** are fully supported: every tool that locates a PLC or device by
name (or with none given) searches project-tree folders recursively, not just the ungrouped
top level — so a PLC or drive organized into a folder in the TIA Portal project tree is found
the same as one sitting at the root.

### What it deliberately does *not* do

- No generic/raw Openness call escape hatch.
- Block deletion is available only through `delete_block`, which needs the block name typed twice.
  Check `get_cross_references` first, because callers of a deleted block break.
- No PROFINET device-name/IP-address assignment yet (hardware is added and addressed, but
  network identity is still a manual step in TIA Portal).
- No tag-table deletion.

---

## 2. Prerequisites

1. **TIA Portal V19**, with Openness enabled:
   `Options → Settings → General → Access for external applications` must allow API access
   (either "All applications", or an explicit allow-list entry for this tool's `.exe`).
   Without this, every call fails with an `EngineeringSecurityException` regardless of how
   correct the code/build is.
2. **Windows group membership**: your Windows account must be a member of the local
   **`Siemens TIA Openness`** security group. If Openness calls fail with *"not member of the
   windows group 'Siemens TIA Openness'"*, an administrator needs to run:
   ```powershell
   net localgroup "Siemens TIA Openness" "<DOMAIN\username>" /add
   ```
   **You must fully sign out and back in** (not just restart the terminal) — group membership
   is baked into the Windows logon token, so a new group membership only takes effect on a
   fresh logon.
3. **.NET 8 SDK** — provides the `dotnet` CLI/MSBuild used to build the tool (the tool itself
   targets `net48`, but building it requires a modern SDK).
4. **.NET Framework 4.8 Developer Pack** — provides the `net48` reference assemblies the
   compiler needs.

Install the last two via winget, from an **interactive** PowerShell window (not a scripted or
CI shell — both installers can trigger a UAC prompt that a non-interactive session can't
click through):

```powershell
winget install Microsoft.DotNet.SDK.8 --accept-package-agreements --accept-source-agreements
winget install Microsoft.DotNet.Framework.DeveloperPack_4 --accept-package-agreements --accept-source-agreements
```

**Optional, for developing the server:** the `openness-lookup` skill (`.claude/skills/openness-lookup`)
searches the Siemens Openness manual. The manual is not included in this repo. Download the V19 PDF
from Siemens and save it in the repo root (git ignores `*.pdf` there). The skill also needs Python with
PyMuPDF (`pip install pymupdf`). Without the PDF it falls back to the help files of the TIA installation.

Verify before building:

```powershell
dotnet --list-sdks
```

---

## 3. Build

```powershell
git clone <this repo> C:\dev\TiaOpennessMcp_v19
cd C:\dev\TiaOpennessMcp_v19
dotnet build -c Release
```

Output: `bin\Release\net48\TiaOpennessMcp.exe`

If the build fails copying the `.exe` because it's locked, an old instance of the server is
still running — stop it first:

```powershell
Stop-Process -Name TiaOpennessMcp -Force
```

### Redeploying during development

`scripts\deploy-local.ps1` stops any running `TiaOpennessMcp.exe`, runs the Release build, and checks that the
exe at `bin\Release\net48` was written. Claude Code starts the server again from the new exe on its next tool call,
so changed code takes effect without restarting Claude.

```powershell
powershell -ExecutionPolicy Bypass -File scripts\deploy-local.ps1
```

Two things still need a new session: the tool list (names, parameters, descriptions) is read when a session starts,
so a new or re-described parameter appears only in a new session. Stopping the server also stops it for any other
session that is open; that session restarts it on its next tool call.

### If your TIA Portal install path differs

`TiaOpennessMcp.csproj` and `Program.cs` both hard-code:

```
C:\Program Files\Siemens\Automation\Portal V19\PublicAPI\V19\
```

as the location of the Openness assembly (`Siemens.Engineering.dll`; V19 has no `net48` subfolder).
If your machine installed TIA Portal somewhere else, update the `HintPath` in the csproj **and**
the `OpennessDir` constant at the top of `Program.cs` to match, then rebuild.

---

## 4. Register the server with Claude Code

MCP servers are registered in Claude Code's user-level config (`%USERPROFILE%\.claude.json`),
not per-project — register it once and it's available in every Claude Code session on that
machine.

One-liner:

```powershell
claude mcp add tia-openness "C:\dev\TiaOpennessMcp_v19\bin\Release\net48\TiaOpennessMcp.exe"
```

Or hand-edit the JSON:

```json
{
  "mcpServers": {
    "tia-openness": {
      "command": "C:\\dev\\TiaOpennessMcp_v19\\bin\\Release\\net48\\TiaOpennessMcp.exe",
      "args": []
    }
  }
}
```

Adjust the path if your clone lives somewhere other than `C:\dev\TiaOpennessMcp_v19`. Restart
Claude Code, or run `/mcp` inside an existing session, to pick it up. `/mcp` also tells you
whether the connection is live — check this first if a tool call ever seems to hang or error
immediately.

**Rebuilding:** every time you rebuild the `.exe`, the running MCP connection goes stale.
Run `/mcp` again in Claude Code after any rebuild to reconnect.

---

## 5. Day-to-day usage

1. Open TIA Portal yourself and open the project you want to work on (any location on disk —
   the tool attaches to whatever's already open, it doesn't need to be told a path).
2. In Claude Code, confirm the server is connected (`/mcp`), then just ask for
   **"attach to the open project"** — this calls `attach_project`.
3. Work normally in conversation: *"list the blocks in this project"*, *"export FC12 so I can
   see its logic"*, *"add a DI16 module to K451 in slot 3"*, *"build a tag table called
   MCC1_IO from this CSV"*. Claude picks the right tool(s) automatically.
4. Watch TIA Portal's window — every change happens live and visibly, exactly as if a human
   were clicking through the UI.
5. Save explicitly when you're happy: **"save the project"** (`save_project`). The server never
   saves on its own, so nothing is written to disk until you ask for it.

### Example: adding a new device and configuring its I/O

1. *"Find the catalog entry for a 1511F-1 PN CPU."* → `find_hardware_catalog` returns the
   exact `TypeIdentifier` (never guess the `/Vx.y` suffix — it almost never matches).
2. *"Add it as device K402."* → `add_hardware`.
3. *"Add a DI16 module in slot 3."* → `add_module` (plugs into the rack/rail container, not
   the device object directly — `list_hardware` shows you the container name first if unsure).
4. *"Set its input address to start at I0.0."* → `set_io_address`.
5. `list_hardware` at any point to see the full tree and confirm nothing conflicts — this is
   the tool to reach for whenever a plug/address operation errors unexpectedly.

### Example: building a PLC tag table from a spreadsheet export

1. Export your tag list to CSV, and either paste it in or point Claude at the file.
2. *"Create a tag table called MCC1_IO."* → `create_tag_table`.
3. Claude formats the rows as `Name|DataType|LogicalAddress|Comment` lines and calls
   `add_tags_bulk` — check the returned per-line `OK:`/`ERROR:` results for anything that
   didn't import (duplicate names are the most common cause).

### Example: converting a LAD/FBD block to SCL

This is one possible use of the block tools, not their primary purpose — `list_blocks`,
`export_block_xml`, `create_scl_block`, and `compile_block` are general-purpose and equally
useful for just reading or authoring logic without any conversion involved.

1. *"List the blocks and tell me which are LAD or FBD."* → `list_blocks`, filtered by
   `Language=LAD` / `Language=FBD`.
2. *"Convert FC1 to SCL."* → `export_block_xml("FC1")` reads the network/rung structure;
   Claude reasons over the XML and drafts equivalent SCL (there's no built-in LAD/FBD→SCL
   converter in Openness — this translation is done by the model, not the API).
3. `create_scl_block("FC1_SCL", <scl>)` writes it as a **new** block, preserving the original
   for side-by-side comparison.
4. `compile_block("FC1_SCL")` surfaces compiler errors/warnings; Claude iterates until clean.
5. Review both blocks in TIA Portal, then *"save the project."*

For blocks with timers, counters, edge-trigger instructions (`R_TRIG`/`F_TRIG`), or nested
block calls, give the generated SCL a careful manual review before deploying — XML export
captures structure faithfully, but semantic equivalence (especially evaluation order) is
worth a second pair of eyes.

---

## 6. Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| `EngineeringSecurityException` / "not member of the windows group..." | Missing Openness Windows group membership, or hasn't taken effect yet | Add to `Siemens TIA Openness` group (§2), then **fully sign out and back in** |
| Build fails: "No .NET SDKs were found" | .NET 8 SDK not installed | Install via winget (§2) |
| Build fails: `MSB3027`/`MSB3021` copying the `.exe` | Old server process still holds the file open | `Stop-Process -Name TiaOpennessMcp -Force`, then rebuild |
| `add_hardware`/`add_module` fails: "No hardware object found with the TypeIdentifier" | Guessed version suffix instead of using the catalog | Call `find_hardware_catalog` first and use its exact `TypeIdentifier` |
| `add_module` fails before running with "An error occurred invoking 'add_module'" | `version` sent as a bare number (e.g. `4.1`), which the MCP client rejects | Pass it with the V prefix, e.g. `V4.1` |
| `add_module` with `version` returns "WARNING: could not align ..." | TIA has no catalog entry for the head or COM060 at that version, so `ChangeType` failed | Check the version exists for those order numbers with `find_hardware_catalog`, or align those items in TIA |
| Renaming a COM800 head item also renames the station | TIA ties the COM800 station name to its head item | Use `rename_device` with `newName` and `newHeadItemName` together; it sets the head first and the station last |
| `add_module` fails: "Could not create the device item at the container" | Tried to plug into the device object instead of its rail/rack container | Check the container name (`Rack_0`, `Rail_0`, `Rail`, ...) via `list_hardware` first |
| `add_module` fails: "No rail/rack container ... found" | Container has a non-default name (e.g. a COM800 rail) | Pass `containerName` with the item name from `list_hardware` |
| `set_io_address` fails: "Module has no address of IoType..." | Looked at the module's own (empty) `Addresses` collection instead of its same-named nested child | This is handled internally now — if it still happens, run `list_hardware` and report the exact device-item name being targeted |
| Runtime `BadImageFormatException` | Bitness mismatch — Openness is x64-only | Confirm build is x64 (`PlatformTarget` in csproj) and TIA Portal install is x64 (standard for V19) |
| Tool calls hang or fail after a rebuild | Claude Code is still talking to the old process | Run `/mcp` in Claude Code to reconnect |

---

## 7. Targeting a different TIA Portal version

This build targets **V19**, which ships a single monolithic `Siemens.Engineering.dll` (no
`net48` subfolder). Newer versions (V21) split it into modular assemblies (`Base`, `Step7`, ...).
The runtime `AssemblyResolve` hook in `Program.cs` loads the DLL (it's referenced with
`Private=false`/`SpecificVersion=false` so it isn't copied next to the `.exe`).
Known V19 differences from V21: `PlcTag`, `PlcTagTable` and `PlcTagTableUserGroup` have a
read-only `Name` (renames go through `SetAttribute("Name", ...)`), and the firewall registry
key is `HKLM\SOFTWARE\Siemens\Automation\Openness\19.0\Whitelist\<exe>\Entry`.

Binaries are **not** cross-compatible between TIA Portal versions, so a build for one version
will not load another version's assemblies. To retarget:

1. Update the `<Reference>` entries in `TiaOpennessMcp.csproj` to point at your target
   version's assembly path(s).
2. Add/remove the `AssemblyResolve` hook in `Program.cs` depending on whether your target
   version uses the split-assembly layout.
3. If hand-writing interchange XML for `import_block_xml`, check the root `<Engineering
   version="..." />` element matches — older versions also reject some attributes newer ones
   accept (e.g. `IsIECCheckEnabled`); TIA Portal's own error messages name the offending
   attribute and line, so fix-and-retry works fine here.
4. Rebuild and re-register (§3–4).

The `Siemens.Engineering*` namespaces themselves (`HW`, `SW`, `Compiler`, ...) are stable
across versions, so the `Tools/` source generally doesn't need changes beyond the reference
paths.
