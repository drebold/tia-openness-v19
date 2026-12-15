using System.ComponentModel;
using ModelContextProtocol.Server;
using Siemens.Engineering;
using Siemens.Engineering.HW;
using Siemens.Engineering.HW.Features;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.ExternalSources;
using Siemens.Engineering.SW.Tags;
using static TiaOpennessMcp.Tools.PlcLookup;

namespace TiaOpennessMcp.Tools;

[McpServerToolType]
public static class BlockTools
{
    [McpServerTool, Description(
        "Lists all program blocks (OBs, FBs, FCs, DBs) in the PLC's program, including their " +
        "current programming language (e.g. LAD, FBD, SCL). Recurses into subfolders.")]
    public static string ListBlocks(TiaSession session, [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            var lines = new List<string>();
            CollectBlocks(plc.BlockGroup, "", lines);
            return lines.Count == 0 ? "No blocks found." : string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    private static void CollectBlocks(PlcBlockGroup group, string path, List<string> lines)
    {
        foreach (PlcBlock block in group.Blocks)
            lines.Add($"{path}{block.Name}\t{block.GetType().Name}\tLanguage={block.ProgrammingLanguage}");

        foreach (PlcBlockUserGroup sub in group.Groups)
            CollectBlocks(sub, $"{path}{sub.Name}/", lines);
    }

    [McpServerTool, Description(
        "Exports a block's logic as TIA Portal interchange XML. This XML contains the network/rung " +
        "structure of LAD or FBD logic, or the interface/member definitions for a DB. Openness has no " +
        "built-in decompiler, so any reading, translation, or analysis of this content is done by " +
        "reasoning over the exported XML directly.")]
    public static string ExportBlockXml(TiaSession session, [Description("Name of the block to export, e.g. 'FC1'")] string blockName, [Description("Optional PLC device name")] string? plcName = null)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            var block = FindBlock(plc.BlockGroup, blockName)
                ?? throw new InvalidOperationException($"Block '{blockName}' not found.");

            var tempDir = Path.Combine(Path.GetTempPath(), "tia-openness-export");
            Directory.CreateDirectory(tempDir);
            var exportPath = Path.Combine(tempDir, $"{blockName}.xml");
            if (File.Exists(exportPath)) File.Delete(exportPath);

            block.Export(new FileInfo(exportPath), ExportOptions.WithDefaults);

            var xml = File.ReadAllText(exportPath);
            var note = VciGuard.UnmappedNote(session.Project, block, blockName, afterwards: false);
            return note == null ? xml : note + "\n" + xml;
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Exports a LAD or FBD block and converts it to SCL inside the server, so the XML never enters the conversation. " +
        "Returns the SCL, then a list of what could not be converted. Covers contacts, coils, AND/OR, comparisons, " +
        "arithmetic (unconditional), MOVE, TON and FC/FB calls. Anything else is written as /*UNSUPPORTED ...*/ and " +
        "listed, so it can be fixed by hand. A block that is inconsistent (just imported or edited) is compiled first, " +
        "because TIA cannot export it otherwise; compiler errors are returned instead of the SCL. " +
        "Check the result with create_scl_block and compile_block before relying on it.")]
    public static string ExportBlockAsScl(
        TiaSession session,
        [Description("Name of the block to convert, e.g. 'TST_1_Motors'")] string blockName,
        [Description("Optional PLC device name")] string? plcName = null,
        [Description("Optional. Creates the converted SCL block under this new name (must not already exist), compiles it, and returns the compile state and the report instead of the SCL text. Saves the SCL from passing through the conversation.")] string? createAs = null)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            var block = FindBlock(plc.BlockGroup, blockName)
                ?? throw new InvalidOperationException($"Block '{blockName}' not found.");

            if (block.ProgrammingLanguage == ProgrammingLanguage.SCL)
                return $"'{blockName}' is already an SCL block, so there is nothing to convert. " +
                       "Use export_block_xml to read its source, or create_scl_block to write a new one.";

            // TIA refuses to export an inconsistent block ("Inconsistent blocks ... cannot be exported"), e.g. one
            // just imported or edited. Compile it first; if that fails, report the compiler errors instead.
            var compileNote = "";
            if (!block.IsConsistent)
            {
                var sourceCompilable = block.GetService<Siemens.Engineering.Compiler.ICompilable>()
                    ?? throw new InvalidOperationException($"Block '{blockName}' is inconsistent and cannot be compiled.");
                var compiledSource = sourceCompilable.Compile();
                if (compiledSource.ErrorCount > 0)
                {
                    var errorLines = new List<string>
                    {
                        $"ERROR: '{blockName}' is inconsistent and compiling it first failed ({compiledSource.ErrorCount} errors, {compiledSource.WarningCount} warnings); it cannot be exported.",
                    };
                    AppendCompilerMessages(compiledSource.Messages, errorLines, "  ");
                    return string.Join("\n", errorLines);
                }
                compileNote = $"// '{blockName}' was inconsistent and was compiled first ({compiledSource.State}).\n";
            }

            var tempDir = Path.Combine(Path.GetTempPath(), "tia-openness-export");
            Directory.CreateDirectory(tempDir);
            var exportPath = Path.Combine(tempDir, $"{blockName}.xml");
            if (File.Exists(exportPath)) File.Delete(exportPath);
            block.Export(new FileInfo(exportPath), ExportOptions.WithDefaults);

            var result = SclConverter.Convert(System.Xml.Linq.XDocument.Load(exportPath), createAs);
            var report = result.Unsupported.Count == 0
                ? "No unsupported elements."
                : $"UNSUPPORTED ({result.Unsupported.Count}):\n" + string.Join("\n", result.Unsupported);

            var vciNote = VciGuard.UnmappedNote(session.Project, block, blockName, afterwards: false);
            if (createAs == null)
                return (vciNote == null ? "" : "// " + vciNote + "\n") + compileNote + result.Scl + "\n\n// " + report.Replace("\n", "\n// ");

            if (plc.BlockGroup.Blocks.Find(createAs) != null)
                throw new InvalidOperationException($"Block '{createAs}' already exists. Pick a different name.");

            // Same external-source route as create_scl_block, then compile the generated block.
            var sclPath = Path.Combine(tempDir, $"{createAs}.scl");
            File.WriteAllText(sclPath, result.Scl);
            var externalSource = plc.ExternalSourceGroup.ExternalSources.CreateFromFile(createAs, sclPath);
            externalSource.GenerateBlocksFromSource();

            var created = FindBlock(plc.BlockGroup, createAs)
                ?? throw new InvalidOperationException($"'{createAs}' was not generated from the SCL.");
            var compilable = created.GetService<Siemens.Engineering.Compiler.ICompilable>()
                ?? throw new InvalidOperationException($"'{createAs}' does not support compilation.");
            var compiled = compilable.Compile();
            var lines = new List<string>
            {
                $"Created '{createAs}' from '{blockName}'. Compile result: {compiled.State} ({compiled.ErrorCount} errors, {compiled.WarningCount} warnings).",
                report,
            };
            AppendCompilerMessages(compiled.Messages, lines, "  ");
            if (vciNote != null) lines.Add(vciNote);
            return string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Creates a new SCL program block in the PLC with the given name and SCL source code. " +
        "If a block with this name already exists, this will fail — choose a different name " +
        "to avoid overwriting an existing block.")]
    public static string CreateSclBlock(
        TiaSession session,
        [Description("Name for the new block, must not already exist")] string blockName,
        [Description("Full SCL source, e.g. 'FUNCTION \"FC1_SCL\" : Void\\nBEGIN\\n  ...\\nEND_FUNCTION'")] string sclSource,
        [Description("Optional PLC device name")] string? plcName = null,
        [Description("Optional block folder path, e.g. 'Motors/Cabinet1'. Missing folders are created. Omit for the program's root block folder")] string? folder = null)
    {
        try
        {
            return CreateSclBlockCore(session, blockName, sclSource, plcName, folder);
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    private static string CreateSclBlockCore(TiaSession session, string blockName, string sclSource, string? plcName, string? folder)
    {
        var plc = FindPlcSoftware(session.Project, plcName);

        var existing = FindBlock(plc.BlockGroup, blockName);
        if (existing != null)
            throw new InvalidOperationException($"Block '{blockName}' already exists. Pick a different name.");

        var targetGroup = folder == null ? null : FindOrCreateBlockFolder(plc.BlockGroup, folder);

        // Write SCL to a temp file and import it via TIA Portal's "external source" mechanism —
        // this is the real Openness pattern: add the .scl file as an external source, then ask it
        // to generate blocks from that source (this is what "Import" does in the TIA Portal UI too).
        var tempDir = Path.Combine(Path.GetTempPath(), "tia-openness-import");
        Directory.CreateDirectory(tempDir);
        var sclPath = Path.Combine(tempDir, $"{blockName}.scl");
        File.WriteAllText(sclPath, sclSource);

        var externalSource = plc.ExternalSourceGroup.ExternalSources.CreateFromFile(blockName, sclPath);
        if (targetGroup == null)
            externalSource.GenerateBlocksFromSource(GenerateBlockOption.None);
        else
            externalSource.GenerateBlocksFromSource(targetGroup, GenerateBlockOption.None);

        return folder == null
            ? $"Created SCL block '{blockName}'."
            : $"Created SCL block '{blockName}' in '{folder}'.";
    }

    /// <summary>
    /// Walks a slash-separated folder path under the block tree, creating each missing level.
    /// Same Find-or-Create pattern as HardwareTools' device folder lookup.
    /// </summary>
    private static PlcBlockUserGroup FindOrCreateBlockFolder(PlcBlockGroup root, string folderPath)
    {
        var segments = folderPath.Split('/').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
        if (segments.Length == 0)
            throw new InvalidOperationException("folder is empty.");

        PlcBlockUserGroup? group = null;
        PlcBlockUserGroupComposition level = root.Groups;
        foreach (var segment in segments)
        {
            group = level.Find(segment) ?? level.Create(segment);
            level = group.Groups;
        }
        return group!;
    }

    /// <summary>
    /// Reads the block name from an interchange XML file: Document/SW.Blocks.*/AttributeList/Name.
    /// Returns null if the file doesn't have that shape.
    /// </summary>
    private static string? ReadBlockNameFromXml(string filePath)
    {
        try
        {
            var doc = System.Xml.Linq.XDocument.Load(filePath);
            var blockElement = doc.Root?.Elements()
                .FirstOrDefault(e => e.Name.LocalName.StartsWith("SW.Blocks.", StringComparison.Ordinal));
            var name = blockElement?.Elements().FirstOrDefault(e => e.Name.LocalName == "AttributeList")
                ?.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value.Trim();
            return string.IsNullOrEmpty(name) ? null : name;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    /// <summary>Slash-separated path of a block folder below the program root; empty for the root itself.</summary>
    private static string BlockFolderPath(PlcBlockGroup group)
    {
        var names = new List<string>();
        for (var g = group as PlcBlockUserGroup; g != null; g = g.Parent as PlcBlockUserGroup)
            names.Insert(0, g.Name);
        return string.Join("/", names);
    }

    [McpServerTool, Description(
        "Imports a GlobalDB (or any block) from a TIA Portal interchange XML file on disk. " +
        "Write the XML file first using your file tools, then call this to create or overwrite the block in TIA Portal. " +
        "Use export_block_xml on an existing DB to understand the required XML structure, then generate a modified version. " +
        "Without folder, a block that already exists stays in its current folder; a new block goes to the root block folder. " +
        "Overwriting replaces the block, which breaks its VCI mapping: if the block is mapped in a VCI workspace the call is " +
        "refused (BLOCKED) unless allowBreakVci=true. Prefer editing the mapped file and vci_sync; ask the user before overriding.")]
    public static string ImportBlockXml(
        TiaSession session,
        [Description("Full path to the XML file to import")] string filePath,
        [Description("Optional PLC device name")] string? plcName = null,
        [Description("Optional block folder path, e.g. 'Motors/Cabinet1'. Missing folders are created. Omit to keep an existing block in its current folder (new blocks go to the root block folder)")] string? folder = null,
        [Description("Replace the block even though it is mapped in VCI, which breaks the mapping. Only set this after the user agreed. Default false.")] bool allowBreakVci = false)
    {
        try
        {
            var file = new FileInfo(filePath);
            if (!file.Exists)
                return $"ERROR: File not found: {filePath}";

            var plc = FindPlcSoftware(session.Project, plcName);

            var importName = ReadBlockNameFromXml(filePath);
            var existing = importName == null ? null : FindBlock(plc.BlockGroup, importName);
            var blocked = VciGuard.Check(session.Project, $"Importing '{importName}'", new IEngineeringObject?[] { existing }, allowBreakVci);
            if (blocked != null)
                return blocked;

            PlcBlockGroup targetGroup;
            if (folder != null)
            {
                targetGroup = FindOrCreateBlockFolder(plc.BlockGroup, folder);
            }
            else
            {
                // Override replaces the block wherever it is, but the result lands in the group we import into.
                // Import into the existing block's own folder so an export/edit/import round trip doesn't move it.
                targetGroup = existing?.Parent as PlcBlockGroup ?? plc.BlockGroup;
            }

            // Look before importing: afterwards the replaced block object is gone. Only an existing block can be unmapped.
            var unmappedNote = VciGuard.UnmappedNote(session.Project, existing, importName ?? "", afterwards: true);

            targetGroup.Blocks.Import(file, ImportOptions.Override);

            var location = BlockFolderPath(targetGroup);
            var imported = location.Length == 0
                ? $"Imported block from {filePath} into the root block folder."
                : $"Imported block from {filePath} into '{location}'.";
            return unmappedNote == null ? imported : imported + "\n" + unmappedNote;
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Compiles a single block and returns the compiler's Success/error state and any messages.")]
    public static string CompileBlock(TiaSession session, [Description("Name of the block to compile")] string blockName, [Description("Optional PLC device name")] string? plcName = null)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            var block = FindBlock(plc.BlockGroup, blockName)
                ?? throw new InvalidOperationException($"Block '{blockName}' not found.");

            var compilable = block.GetService<Siemens.Engineering.Compiler.ICompilable>()
                ?? throw new InvalidOperationException($"Block '{blockName}' does not support compilation.");

            var result = compilable.Compile();

            var lines = new List<string> { $"Compile result: {result.State} ({result.ErrorCount} errors, {result.WarningCount} warnings)." };
            AppendCompilerMessages(result.Messages, lines, "  ");
            return string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    [McpServerTool, Description(
        "Renames a program block (OB, FB, FC or DB). TIA applies the same naming rules as in the editor and rejects " +
        "a name that is already taken. Compile afterwards and check the callers.")]
    public static string RenameBlock(
        TiaSession session,
        [Description("Current name of the block")] string blockName,
        [Description("New name of the block")] string newName,
        [Description("Optional PLC device name")] string? plcName = null)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            var block = FindBlock(plc.BlockGroup, blockName)
                ?? throw new InvalidOperationException($"Block '{blockName}' not found.");

            block.Name = newName;
            return $"OK: renamed {block.GetType().Name} '{blockName}' to '{block.Name}'.";
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    [McpServerTool, Description(
        "Deletes a program block (OB, FB, FC or DB) from the PLC, e.g. a LAD or FBD block once its SCL replacement " +
        "is in place. Requires confirmName to equal blockName, so a typo cannot delete the wrong block. Check " +
        "get_cross_references first: other blocks that still call the deleted block will break. TIA refuses to " +
        "delete an instance DB that is still in use. This cannot be undone.")]
    public static string DeleteBlock(
        TiaSession session,
        [Description("Name of the block to delete, e.g. 'TST_1_Motors'")] string blockName,
        [Description("Must be exactly the same as blockName. Guards against deleting the wrong block.")] string confirmName,
        [Description("Optional PLC device name")] string? plcName = null)
    {
        try
        {
            if (confirmName != blockName)
                return $"ERROR: confirmName '{confirmName}' does not match blockName '{blockName}'. Nothing deleted.";

            var plc = FindPlcSoftware(session.Project, plcName);
            var block = FindBlock(plc.BlockGroup, blockName)
                ?? throw new InvalidOperationException($"Block '{blockName}' not found.");

            var kind = block.GetType().Name;
            block.Delete();
            return $"OK: deleted {kind} '{blockName}'.";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Deletes an external source file (an SCL file added with create_scl_block) from the project's External source " +
        "files. Deleting a block does not remove its source, so use this to clean up after a block is deleted. " +
        "Requires confirmName to equal sourceName. This cannot be undone.")]
    public static string DeleteExternalSource(
        TiaSession session,
        [Description("Name of the external source file, e.g. 'TST_1_Motors_SCL3'")] string sourceName,
        [Description("Must be exactly the same as sourceName. Guards against deleting the wrong source.")] string confirmName,
        [Description("Optional PLC device name")] string? plcName = null)
    {
        try
        {
            if (confirmName != sourceName)
                return $"ERROR: confirmName '{confirmName}' does not match sourceName '{sourceName}'. Nothing deleted.";

            var plc = FindPlcSoftware(session.Project, plcName);
            var source = plc.ExternalSourceGroup.ExternalSources.Find(sourceName)
                ?? throw new InvalidOperationException($"External source '{sourceName}' not found.");
            source.Delete();
            return $"OK: deleted external source '{sourceName}'.";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    /// <summary>Adds every compiler message, including nested ones, as 'State Path: Description' lines.</summary>
    internal static void AppendCompilerMessages(Siemens.Engineering.Compiler.CompilerResultMessageComposition messages, List<string> lines, string indent)
    {
        foreach (var message in messages)
        {
            lines.Add($"{indent}{message.State} {message.Path}: {message.Description}");
            AppendCompilerMessages(message.Messages, lines, indent + "  ");
        }
    }
}
