using System.ComponentModel;
using ModelContextProtocol.Server;
using Siemens.Engineering;
using Siemens.Engineering.SW.Tags;
using static TiaOpennessMcp.Tools.PlcLookup;

namespace TiaOpennessMcp.Tools;

/// <summary>Tag tables as a whole: listing, renaming, deleting, folders, and SimaticML export/import.</summary>
[McpServerToolType]
public static class TagTableTools
{
    [McpServerTool, Description(
        "Lists the PLC's tag tables with their folder path, tag and user-constant counts, last change time, and which " +
        "one is the default table. Also lists empty tag table folders.")]
    public static string ListTagTables(
        TiaSession session,
        [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            var lines = new List<string> { "Table\tTags\tUserConstants\tModified\tDefault" };
            foreach (var (folder, table) in AllTagTables(plc.TagTableGroup))
                lines.Add($"{folder}{table.Name}\t{table.Tags.Count}\t{table.UserConstants.Count}\t" +
                          $"{table.ModifiedTimeStamp:yyyy-MM-dd HH:mm:ss}\t{(table.IsDefault ? "yes" : "")}");

            var emptyFolders = new List<string>();
            CollectEmptyFolders(plc.TagTableGroup, "", emptyFolders);
            if (emptyFolders.Count > 0)
                lines.Add("Empty folders: " + string.Join(", ", emptyFolders));
            return string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    private static void CollectEmptyFolders(PlcTagTableGroup group, string path, List<string> result)
    {
        foreach (PlcTagTableUserGroup sub in group.Groups)
        {
            var subPath = $"{path}{sub.Name}";
            if (sub.TagTables.Count == 0 && sub.Groups.Count == 0)
                result.Add(subPath);
            CollectEmptyFolders(sub, subPath + "/", result);
        }
    }

    [McpServerTool, Description(
        "Renames a PLC tag table. Tags keep their names, so blocks are not affected. Openness V19 cannot set the name " +
        "directly, so the table is exported, deleted and re-imported under the new name (restored if that fails). " +
        "The default tag table cannot be renamed. The table is replaced, which breaks its VCI mapping: if it is mapped in a " +
        "VCI workspace the call is refused (BLOCKED) unless allowBreakVci=true; ask the user before overriding.")]
    public static string RenameTagTable(
        TiaSession session,
        [Description("Current name of the tag table (may be inside a folder)")] string tableName,
        [Description("New name for the tag table")] string newName,
        [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null,
        [Description("Replace the table even though it is mapped in VCI, which breaks the mapping. Only set this after the user agreed. Default false.")] bool allowBreakVci = false)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            var table = RequireTagTable(plc, tableName);
            var blocked = VciGuard.Check(session.Project, $"Renaming tag table '{tableName}'", new IEngineeringObject?[] { table }, allowBreakVci);
            if (blocked != null)
                return blocked;
            var renamed = RewriteTagTable(table, newName, null); // V19: PlcTagTable.Name is read-only
            return $"OK: renamed tag table '{tableName}' to '{renamed.Name}'.";
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    [McpServerTool, Description(
        "Deletes a PLC tag table together with all its tags and user constants. Blocks that use those tags break, so " +
        "check list_tags and get_cross_references first, or export_tag_table_xml as a backup. The default tag table " +
        "cannot be deleted. Requires confirmName to equal tableName. This cannot be undone.")]
    public static string DeleteTagTable(
        TiaSession session,
        [Description("Name of the tag table to delete")] string tableName,
        [Description("Must be exactly the same as tableName. Guards against deleting the wrong table")] string confirmName,
        [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null)
    {
        try
        {
            if (confirmName != tableName)
                return $"ERROR: confirmName '{confirmName}' does not match tableName '{tableName}'. Nothing deleted.";

            var plc = FindPlcSoftware(session.Project, plcName);
            var table = RequireTagTable(plc, tableName);
            if (table.IsDefault)
                return $"ERROR: '{tableName}' is the default tag table, which TIA Portal does not allow to be deleted.";

            var tags = table.Tags.Count;
            var constants = table.UserConstants.Count;
            table.Delete();
            return $"OK: deleted tag table '{tableName}' ({tags} tags, {constants} user constants).";
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    [McpServerTool, Description(
        "Creates a folder under 'PLC tags' in the PLC's project tree. A nested path such as 'IO/Cabinet1' is created level " +
        "by level, and folders that already exist are reused. Put new tables in it with create_tag_table's folder parameter " +
        "or import_tag_table_xml's folder parameter. (create_folder is for device folders, not tag tables.)")]
    public static string CreateTagTableFolder(
        TiaSession session,
        [Description("Folder path under 'PLC tags', e.g. 'IO' or 'IO/Cabinet1'")] string folderPath,
        [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            var existed = FindTagTableFolder(plc.TagTableGroup, folderPath, create: false) != null;
            FindTagTableFolder(plc.TagTableGroup, folderPath, create: true);
            return existed ? $"OK: folder '{folderPath}' already exists." : $"OK: created folder '{folderPath}'.";
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    [McpServerTool, Description(
        "Renames a tag table folder under 'PLC tags'. Only the last level of the path is renamed. Openness V19 cannot " +
        "set the name directly, so the tables are exported, the folder is recreated under the new name and the tables " +
        "are re-imported (restored if that fails). Tag names do not change, so blocks are not affected. Every table in the " +
        "folder is replaced, which breaks their VCI mappings: if any is mapped in a VCI workspace the call is refused " +
        "(BLOCKED) unless allowBreakVci=true; ask the user before overriding.")]
    public static string RenameTagTableFolder(
        TiaSession session,
        [Description("Path of the folder to rename, e.g. 'IO/Cabinet1'")] string folderPath,
        [Description("New name for the folder (a single name, not a path)")] string newName,
        [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null,
        [Description("Replace the tables even though some are mapped in VCI, which breaks those mappings. Only set this after the user agreed. Default false.")] bool allowBreakVci = false)
    {
        try
        {
            if (newName.Contains("/"))
                return "ERROR: newName must be a single folder name, not a path.";
            var plc = FindPlcSoftware(session.Project, plcName);
            var folder = FindTagTableFolder(plc.TagTableGroup, folderPath, create: false)
                         ?? throw new InvalidOperationException($"No tag table folder '{folderPath}' found.");
            var affected = AllTagTables(folder).Select(t => (IEngineeringObject?)t.Table).Append(folder);
            var blocked = VciGuard.Check(session.Project, $"Renaming tag table folder '{folderPath}'", affected.ToList(), allowBreakVci);
            if (blocked != null)
                return blocked;
            var moved = RenameTagTableFolderViaXml(folder, newName); // V19: PlcTagTableUserGroup.Name is read-only
            return $"OK: renamed folder '{folderPath}' to '{newName}' ({moved} tag tables moved).";
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    [McpServerTool, Description(
        "Deletes a tag table folder under 'PLC tags', including every subfolder, tag table, tag and user constant in it. " +
        "Blocks that use those tags break. Requires confirmName to equal folderPath. This cannot be undone.")]
    public static string DeleteTagTableFolder(
        TiaSession session,
        [Description("Path of the folder to delete, e.g. 'IO/Cabinet1'")] string folderPath,
        [Description("Must be exactly the same as folderPath. Guards against deleting the wrong folder")] string confirmName,
        [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null)
    {
        try
        {
            if (confirmName != folderPath)
                return $"ERROR: confirmName '{confirmName}' does not match folderPath '{folderPath}'. Nothing deleted.";

            var plc = FindPlcSoftware(session.Project, plcName);
            var folder = FindTagTableFolder(plc.TagTableGroup, folderPath, create: false)
                         ?? throw new InvalidOperationException($"No tag table folder '{folderPath}' found.");
            var tables = AllTagTables(folder).ToList();
            var tags = tables.Sum(t => t.Table.Tags.Count);
            folder.Delete();
            return $"OK: deleted folder '{folderPath}' ({tables.Count} tag tables, {tags} tags).";
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    [McpServerTool, Description(
        "Exports a PLC tag table (its tags and user constants) to a SimaticML XML file. Use it as a backup before " +
        "deleting, to copy a table to another PLC or project with import_tag_table_xml, or to bulk-edit the XML. " +
        "Returns the file path; set returnXml to also get the XML text (can be large).")]
    public static string ExportTagTableXml(
        TiaSession session,
        [Description("Name of the tag table to export (may be inside a folder)")] string tableName,
        [Description("Optional full path of the .xml file to write; an existing file is overwritten. Omit to write to %TEMP%\\tia-openness-export\\<table>.xml")] string? filePath = null,
        [Description("Also return the XML text (default false)")] bool returnXml = false,
        [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            var table = RequireTagTable(plc, tableName);

            if (string.IsNullOrWhiteSpace(filePath))
            {
                var tempDir = Path.Combine(Path.GetTempPath(), "tia-openness-export");
                Directory.CreateDirectory(tempDir);
                filePath = Path.Combine(tempDir, $"{SafeFileName(table.Name)}.xml");
            }
            var file = new FileInfo(filePath!);
            file.Directory?.Create();
            if (file.Exists) file.Delete();

            table.Export(file, ExportOptions.WithDefaults);

            var summary = $"OK: exported tag table '{table.Name}' ({table.Tags.Count} tags, {table.UserConstants.Count} user constants) to {file.FullName}";
            return returnXml ? summary + "\n\n" + File.ReadAllText(file.FullName) : summary;
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    [McpServerTool, Description(
        "Imports a PLC tag table from a SimaticML XML file (e.g. one written by export_tag_table_xml). The table name " +
        "comes from the file. If a table with that name is in the target folder, the import fails unless overwrite is " +
        "true, which replaces it. Overwrite only replaces a table in the same folder: a same-named table in another " +
        "folder always makes the import fail, because table names and tag names are unique per PLC. To move a table " +
        "into another folder: export it, delete it, then import it with folder (keep the file in case the import fails). " +
        "Overwriting replaces the table, which breaks its VCI mapping: if the table is mapped in a VCI workspace the call is " +
        "refused (BLOCKED) unless allowBreakVci=true; ask the user before overriding.")]
    public static string ImportTagTableXml(
        TiaSession session,
        [Description("Full path of the .xml file to import")] string filePath,
        [Description("Optional tag table folder path, e.g. 'IO/Cabinet1'. Missing folders are created. Omit for the root of 'PLC tags'")] string? folder = null,
        [Description("Replace a tag table of the same name in the target folder (default false)")] bool overwrite = false,
        [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null,
        [Description("Replace the table even though it is mapped in VCI, which breaks the mapping. Only set this after the user agreed. Default false.")] bool allowBreakVci = false)
    {
        try
        {
            var file = new FileInfo(filePath);
            if (!file.Exists)
                return $"ERROR: File not found: {filePath}";

            var plc = FindPlcSoftware(session.Project, plcName);
            PlcTagTableGroup target = string.IsNullOrWhiteSpace(folder)
                ? plc.TagTableGroup
                : FindTagTableFolder(plc.TagTableGroup, folder!, create: true)!;

            if (overwrite)
            {
                var existing = ReadTagTableNamesFromXml(filePath)
                    .Select(n => (IEngineeringObject?)target.TagTables.Find(n)).ToList();
                var blocked = VciGuard.Check(session.Project, "Importing with overwrite", existing, allowBreakVci);
                if (blocked != null)
                    return blocked;
            }

            var imported = target.TagTables.Import(file, overwrite ? ImportOptions.Override : ImportOptions.None);
            var names = imported.Select(t => $"'{t.Name}' ({t.Tags.Count} tags, {t.UserConstants.Count} user constants)");
            return $"OK: imported {string.Join(", ", names)}" +
                   (string.IsNullOrWhiteSpace(folder) ? "." : $" into '{folder}'.");
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    /// <summary>Names of the tag tables in an exported XML file: Document/SW.Tags.PlcTagTable/AttributeList/Name.</summary>
    private static List<string> ReadTagTableNamesFromXml(string filePath)
    {
        try
        {
            var doc = System.Xml.Linq.XDocument.Load(filePath);
            return doc.Root?.Elements().Where(e => e.Name.LocalName == "SW.Tags.PlcTagTable")
                .Select(t => t.Elements().FirstOrDefault(e => e.Name.LocalName == "AttributeList")
                    ?.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value.Trim())
                .Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).ToList() ?? new List<string>();
        }
        catch (System.Xml.XmlException)
        {
            return new List<string>();
        }
    }

    private static string SafeFileName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name;
    }
}
