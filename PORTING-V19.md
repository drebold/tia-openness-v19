# Porting brief: TIA Openness MCP, V21 → V19

You are on a VM with TIA Portal V19. This repo is a working MCP server for TIA Portal **V21**
(C#, net48, x64). Port it to **V19** as a separate copy. There is no need to keep V21
support in this copy.

## Goal

- The server builds against the V19 Openness assemblies, puts its output in `bin\Release\net48`, and starts from Claude Code.
- Every tool in `Tools/` either works against a V19 test project, or is cleanly disabled and listed (see "Done when").
- Do not fake a feature V19 lacks. If an API doesn't exist in V19, the tool returns a clear
  "not supported in V19" message (or is removed), and you list it.

## Before you start

1. `git init` and commit the repo as received, so the V19 changes show up as one clean diff.
2. Find the V19 Openness folder and check what's in it. It should be
   `C:\Program Files\Siemens\Automation\Portal V19\PublicAPI\V19\`, with a single
   `Siemens.Engineering.dll` plus `Siemens.Engineering.xml`, and **no `net48` subfolder**. That differs from V21,
   which splits the API into `Siemens.Engineering.Base.dll`, `Siemens.Engineering.Step7.dll`, ... under `net48\`.
   Use whatever is actually on disk.
3. Check that the Windows user is in the local `Siemens TIA Openness` group (it needs a fresh logon after being added).

## Known V21-specific spots (change these)

| File | What | Change |
|---|---|---|
| `TiaOpennessMcp.csproj` | Two `<Reference>`s: `Siemens.Engineering.Base` and `Siemens.Engineering.Step7`, HintPath `...\Portal V21\PublicAPI\V21\net48\` | Replace both with one reference to the V19 `Siemens.Engineering.dll`. Keep `Private=false` and `SpecificVersion=false`. Update the comment. |
| `Program.cs` | `OpennessDir` const = V21 `net48` path; comment about the V21 split | Point it at the V19 folder. Keep the `AssemblyResolve` hook: the DLL is not copied locally (`Private=false`), so it still has to be resolved at runtime. |
| `.claude/skills/openness-lookup/scripts/search_docs.py` (`find_api_dir`) | Globs `Portal V*\PublicAPI\V*\net48` | V19 has no `net48` subfolder, so the skill finds nothing. Make the glob also accept `PublicAPI\V*` (directory containing `Siemens.Engineering*.dll`), or set `TIA_OPENNESS_API_DIR`. |
| `.claude/skills/openness-lookup/scripts/Inspect-Openness.ps1` | Same `...\V*\net48` glob | Same fix. |
| `.claude/skills/openness-lookup/SKILL.md` | Mentions the `net48` path and the V21 split | Update the text to match V19. |
| `.claude/skills/openness-lookup/cache/*.json` | Cache of the **V21** manual PDF | Delete it. |
| `TIA Portal Openness_ API_full.pdf` (repo root) | The **V21** manual | Replace it with the V19 Openness manual. The skill searches every `*.pdf` in the repo root except README.pdf. |
| `search_docs.py` `DEFAULT_PDF`, `.mcp.json` | Hard-coded `C:\dev\TiaOpennessMcp\...` | Fix if the repo lives somewhere else on the VM. |
| `scripts/register-allowlist.ps1` | Writes `HKLM:\SOFTWARE\Siemens\Automation\Openness\AllowList\TiaOpennessMcp.exe\Entry` | **Check** the V19 manual, section "TIA Portal Openness firewall". Older versions used a version-specific key and/or `Whitelist` instead of `AllowList`. Adjust the key path. |
| `README.md` | Says V21 everywhere: prerequisites, the install path section, §7 "Targeting a different TIA Portal version" | Update for V19. |

## Use the compiler to find the API differences

After changing the references, run `dotnet build -c Release` and fix each error. For each
one, use the `openness-lookup` skill (once its paths are fixed) to find the V19 equivalent
from the DLL and the XML docs. Don't answer from memory. The namespaces (`Siemens.Engineering.HW`,
`.SW`, `.Compiler`, ...) are expected to be the same, so most of `Tools/` should compile unchanged.

APIs this code uses that are most likely to be newer than V19, or to differ there. Check each
even if it compiles:

- `CompareTools.cs`: `plc.CompareTo(MasterCopy)` (compare a PLC to a library master copy).
- `BlockTools.cs`: `ExternalSource.GenerateBlocksFromSource(targetGroup, GenerateBlockOption)`.
  The overload that takes a target group may be newer than the plain `GenerateBlocksFromSource(GenerateBlockOption)`.
  If it's missing, generate into the root, then move the block, or drop folder support for `create_scl_block`.
- `HardwareTools.cs`: `HwUtilities.Find("ModuleInformationProvider")`, `ChangeType(...)`,
  `MasterCopies.Create(source)` (used by `copy_device`).
- `CrossReferenceTools.cs`: `CrossReferenceService` and `CrossReferenceFilter` values.
- `NetworkTools.cs`: attribute names passed to `GetAttribute` and `SetAttribute` (`Address`, `SubnetMask`, ...).
  These compile no matter what and only fail at runtime.

## Runtime differences the compiler won't catch

- **SimaticML XML.** `SclConverter.cs` parses exported LAD/FBD XML by element local names
  (`SW.Blocks.FC`, `SW.Blocks.CompileUnit`, FlgNet parts). Test `export_block_as_scl` on real V19
  LAD and FBD blocks and fix any structure differences.
- **Import XML.** V19 rejects some attributes that V21 accepts. TIA's error names the attribute
  and line. `import_block_xml` and `import_tag_table_xml` should be tested with files *exported from V19*, not V21.
- **Attribute names** in `GetAttribute` and `SetAttribute` calls (hardware and network tools).

## Build, deploy, test

- Build output: `bin\Release\net48` only. Do not create a `net8.0-windows` output. Point `~/.claude.json` (user-wide
  `tia-openness` server) at `bin\Release\net48\TiaOpennessMcp.exe`.
- `scripts\deploy-local.ps1` stops the running server, builds, and re-registers the AllowList entry.
  Start a new Claude session to see changed tool schemas.
- Test against a **throwaway V19 project outside this repo**: one PLC, a couple of LAD/FBD/SCL blocks,
  a tag table, a library master copy, some IO hardware on a PROFINET subnet. Leave no project files or exports in the repo.
- Exercise every tool at least once: list, create, edit, export/import round trip, compile, delete.

## Done when

- It builds clean against V19 with no V21 paths left (`grep -ri "v21"` only finds history notes, if any).
- `openness-lookup` finds the V19 DLL, XML and PDF.
- Every tool was tested against V19. Finish with a short table: tool | works / changed (how) / disabled (why).
- All the changes are committed in the new repo.
