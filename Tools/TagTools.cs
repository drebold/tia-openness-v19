using System.ComponentModel;
using System.Linq;
using ModelContextProtocol.Server;
using Siemens.Engineering;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Tags;
using static TiaOpennessMcp.Tools.PlcLookup;

namespace TiaOpennessMcp.Tools;

[McpServerToolType]
public static class TagTools
{
    [McpServerTool, Description(
        "Creates a new PLC tag table. Use this once before add_tags_bulk to create the table those tags will live in.")]
    public static string CreateTagTable(
        TiaSession session,
        [Description("Name for the new tag table, e.g. 'MCC1_IO'")] string tableName,
        [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null,
        [Description("Optional tag table folder path, e.g. 'IO/Cabinet1'. Missing folders are created. Omit for the root of 'PLC tags'")] string? folder = null)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            PlcTagTableGroup target = string.IsNullOrWhiteSpace(folder)
                ? plc.TagTableGroup
                : FindTagTableFolder(plc.TagTableGroup, folder!, create: true)!;
            var table = target.TagTables.Create(tableName);
            return string.IsNullOrWhiteSpace(folder)
                ? $"Created tag table '{table.Name}'."
                : $"Created tag table '{table.Name}' in '{folder}'.";
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    [McpServerTool, Description(
        "Lists PLC tags: table, name, data type, address, HMI flags (A=accessible, V=visible, W=writable) and comment, " +
        "one tab-separated line per tag. Searches every tag table (including ones in folders) unless tableName is given. " +
        "Use list_tag_tables for an overview and list_constants for constants.")]
    public static string ListTags(
        TiaSession session,
        [Description("Optional tag table to list. Omit to list every table")] string? tableName = null,
        [Description("Optional case-insensitive substring the tag name, address or comment must contain, e.g. 'Motor' or '%Q12'")] string? filter = null,
        [Description("Maximum number of tags to return (default 500)")] int maxResults = 500,
        [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            var language = session.Project.LanguageSettings.EditingLanguage;
            var tables = TablesToList(plc, tableName);

            var lines = new List<string> { "Table\tName\tDataType\tAddress\tHMI\tComment" };
            var matched = 0;
            foreach (var (folder, table) in tables)
            {
                foreach (PlcTag tag in table.Tags)
                {
                    var comment = OneLine(GetText(tag.Comment, language));
                    if (!string.IsNullOrEmpty(filter) &&
                        tag.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                        (tag.LogicalAddress ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                        comment.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    matched++;
                    if (matched > maxResults) continue;
                    var hmi = (tag.ExternalAccessible ? "A" : "-") + (tag.ExternalVisible ? "V" : "-") + (tag.ExternalWritable ? "W" : "-");
                    lines.Add($"{folder}{table.Name}\t{tag.Name}\t{tag.DataTypeName}\t{tag.LogicalAddress}\t{hmi}\t{comment}");
                }
            }

            if (matched == 0)
                return string.IsNullOrEmpty(filter) ? "No tags found." : $"No tags match '{filter}'.";
            if (matched > maxResults)
                lines.Add($"... {matched - maxResults} more not shown ({matched} matched). Narrow with tableName or filter, or raise maxResults.");
            return string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    [McpServerTool, Description(
        "Creates many PLC tags at once in an existing tag table (create it first with create_tag_table). " +
        "tagLines is one tag per line, pipe-delimited: Name|DataType|LogicalAddress|Comment. " +
        "DataType is a TIA type name, e.g. 'Bool', 'Int', 'Word'. LogicalAddress uses TIA syntax with a leading " +
        "'%', e.g. '%I0.0', '%Q210.5', '%IW100'. Comment may be empty. Returns one result line per input line " +
        "so partial failures (e.g. a duplicate name) are visible without aborting the whole batch.")]
    public static string AddTagsBulk(
        TiaSession session,
        [Description("Name of the existing tag table to add tags to (may be inside a folder)")] string tableName,
        [Description("One tag per line: Name|DataType|LogicalAddress|Comment")] string tagLines,
        [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            var table = FindTagTable(plc.TagTableGroup, tableName)
                ?? throw new InvalidOperationException($"No tag table named '{tableName}' found. Call create_tag_table first.");
            var language = session.Project.LanguageSettings.EditingLanguage;

            var results = new List<string>();
            var lines = tagLines.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;

                var parts = line.Split('|');
                if (parts.Length < 3)
                {
                    results.Add($"ERROR: malformed line (need at least Name|DataType|LogicalAddress): '{line}'");
                    continue;
                }

                var name = parts[0].Trim();
                var dataType = parts[1].Trim();
                var address = parts[2].Trim();
                var comment = parts.Length > 3 ? parts[3].Trim() : "";

                try
                {
                    var tag = table.Tags.Create(name, dataType, address);
                    if (comment.Length > 0)
                    {
                        var commentItem = (language != null ? tag.Comment.Items.Find(language) : null)
                                          ?? tag.Comment.Items.FirstOrDefault();
                        if (commentItem != null) commentItem.Text = comment;
                    }
                    results.Add($"OK: {name}");
                }
                catch (Exception ex)
                {
                    results.Add($"ERROR on '{name}': {ex.GetType().Name}: {ex.Message}");
                }
            }

            return string.Join("\n", results);
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    [McpServerTool, Description(
        "Edits existing PLC tags in bulk: rename, comment, data type, address and HMI flags. tagLines is one tag " +
        "per line: the tag's current name, then only the fields to change as key=value, separated by '|', e.g. " +
        "'Motor1_Run | name=M1_Run | comment=Runs motor 1' or 'Valve3_Open | address=%Q12.3'. Keys: name, comment " +
        "(the project's editing language), comment.<culture> (e.g. comment.de-DE), type, address, hmiAccessible, " +
        "hmiVisible, hmiWritable (true/false). Fields you leave out are unchanged; 'comment=' clears the comment. " +
        "Values cannot contain '|'. Changing type or address can break blocks that use the tag, as in the TIA editor. " +
        "Renames are applied after the other fields. Openness V19 cannot set a tag name directly, so a rename " +
        "re-imports the tag's whole table from edited XML. Blocks that use the tag are found through cross references, " +
        "patched and re-imported (Override) so they keep compiling; set updateBlocks=false to skip that. Returns one " +
        "result line per tag listing what was applied and " +
        "what failed, so one bad field doesn't stop the rest. A rename replaces the table and the blocks that use the " +
        "tag, which breaks their VCI mappings: if any of them is mapped in a VCI workspace the rename is refused " +
        "(BLOCKED) unless allowBreakVci=true; ask the user before overriding. Other fields are not affected.")]
    public static string EditTags(
        TiaSession session,
        [Description("One tag per line: CurrentName | key=value | key=value ...")] string tagLines,
        [Description("Optional tag table to look in. Omit to search every tag table of the PLC (tag names are unique per PLC).")] string? tableName = null,
        [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null,
        [Description("On a rename, also update the blocks that use the tag (default true)")] bool updateBlocks = true,
        [Description("Rename even though the table or a using block is mapped in VCI, which breaks those mappings. Only set this after the user agreed. Default false.")] bool allowBreakVci = false)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            var onlyTable = string.IsNullOrWhiteSpace(tableName) ? null : RequireTagTable(plc, tableName!);

            var languages = session.Project.LanguageSettings;
            var results = new List<string>();
            foreach (var rawLine in tagLines.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                results.Add(EditOneTag(line, session.Project, plc, onlyTable, languages, updateBlocks, allowBreakVci));
            }
            return results.Count == 0 ? "ERROR: no tag lines given." : string.Join("\n", results);
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    private static readonly string[] EditKeys =
        { "name", "comment", "type", "address", "hmiaccessible", "hmivisible", "hmiwritable" };

    private static string EditOneTag(string line, Project project, PlcSoftware plc, PlcTagTable? onlyTable, LanguageSettings languages, bool updateBlocks, bool allowBreakVci)
    {
        var parts = line.Split('|');
        var tagName = parts[0].Trim();

        // Parse and validate every field before touching the tag, so a typo in a key changes nothing.
        var fields = new List<KeyValuePair<string, string>>();
        foreach (var part in parts.Skip(1))
        {
            if (part.Trim().Length == 0) continue;
            var eq = part.IndexOf('=');
            if (eq < 0)
                return $"ERROR on '{tagName}': field '{part.Trim()}' is not key=value; nothing changed.";
            var key = part.Substring(0, eq).Trim();
            var value = part.Substring(eq + 1).Trim();
            var keyLower = key.ToLowerInvariant();
            if (!EditKeys.Contains(keyLower) && !keyLower.StartsWith("comment."))
                return $"ERROR on '{tagName}': unknown key '{key}' (use {string.Join(", ", EditKeys)}, comment.<culture>); nothing changed.";
            if (keyLower.StartsWith("hmi") && !bool.TryParse(value, out _))
                return $"ERROR on '{tagName}': {key} must be true or false, not '{value}'; nothing changed.";
            fields.Add(new KeyValuePair<string, string>(keyLower, value));
        }
        if (fields.Count == 0)
            return $"ERROR on '{tagName}': no fields to change.";

        var tag = onlyTable != null ? onlyTable.Tags.Find(tagName) : FindTagInAllTables(plc.TagTableGroup, tagName);
        if (tag == null)
            return $"ERROR on '{tagName}': tag not found" + (onlyTable != null ? $" in table '{onlyTable.Name}'." : " in any tag table.");

        // A rename replaces the tag's table and every block that uses the tag; check those for VCI mappings first,
        // so nothing (not even the other fields on this line) is changed when it is blocked.
        if (fields.Any(f => f.Key == "name") && tag.Parent is PlcTagTable ownerTable)
        {
            var affected = new List<IEngineeringObject?> { ownerTable };
            if (updateBlocks)
                affected.AddRange(TagReferenceUpdater.FindReferencingBlocks(plc, tag));
            var blocked = VciGuard.Check(project, $"Renaming tag '{tagName}'", affected, allowBreakVci);
            if (blocked != null)
                return $"ERROR on '{tagName}': {blocked}";
        }

        var applied = new List<string>();
        var failed = new List<string>();
        string? newName = null;
        var blockNote = "";
        // Rename last, so a failed rename leaves the other changes reported under the name the caller used.
        foreach (var field in fields.OrderBy(f => f.Key == "name" ? 1 : 0))
        {
            try
            {
                switch (field.Key)
                {
                    case "name":
                        // V19: PlcTag.Name is read-only; rewrite the table via XML.
                        if (tag.Parent is not PlcTagTable parentTable)
                            throw new InvalidOperationException("Cannot find the tag's table.");
                        var oldName = tag.Name;
                        var blocks = updateBlocks ? TagReferenceUpdater.Prepare(plc, tag, oldName, field.Value) : null;
                        RewriteTagTable(parentTable, null,
                            new Dictionary<string, string> { [oldName] = field.Value });
                        newName = field.Value;
                        blockNote = blocks?.Apply() ?? "";
                        break;
                    case "type": tag.DataTypeName = field.Value; break;
                    case "address": tag.LogicalAddress = field.Value; break;
                    case "hmiaccessible": tag.ExternalAccessible = bool.Parse(field.Value); break;
                    case "hmivisible": tag.ExternalVisible = bool.Parse(field.Value); break;
                    case "hmiwritable": tag.ExternalWritable = bool.Parse(field.Value); break;
                    default: // comment or comment.<culture>
                        SetText(tag.Comment, ResolveCommentLanguage(languages, field.Key), field.Value);
                        break;
                }
                applied.Add(field.Key);
            }
            catch (Exception ex)
            {
                failed.Add($"{field.Key}: {ex.Message}");
            }
        }

        // The tag object is stale after a rename (its table was re-imported), so use the name we wrote.
        var label = applied.Contains("name") ? $"{tagName} -> {newName}" : tagName;
        var note = blockNote.Length > 0 ? " | " + blockNote : "";
        if (failed.Count == 0)
            return $"OK: {label} ({string.Join(", ", applied)})" + note;
        var done = applied.Count > 0 ? $"applied {string.Join(", ", applied)}; " : "";
        return $"{(applied.Count > 0 ? "PARTIAL" : "ERROR")} on '{label}': {done}failed {string.Join("; ", failed)}" + note;
    }

    [McpServerTool, Description(
        "Deletes PLC tags. tagNames is one tag name per line. confirmCount must equal the number of names given, so a " +
        "pasted list with extra lines cannot delete more than intended. Blocks that still use a deleted tag break, so " +
        "check get_cross_references first. Returns one result line per tag. This cannot be undone.")]
    public static string DeleteTags(
        TiaSession session,
        [Description("One tag name per line")] string tagNames,
        [Description("Number of tag names in tagNames. Must match, or nothing is deleted")] int confirmCount,
        [Description("Optional tag table to look in. Omit to search every tag table")] string? tableName = null,
        [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null)
    {
        try
        {
            var names = tagNames.Split('\n').Select(n => n.Trim()).Where(n => n.Length > 0).ToList();
            if (names.Count == 0)
                return "ERROR: no tag names given.";
            if (names.Count != confirmCount)
                return $"ERROR: confirmCount is {confirmCount} but {names.Count} names were given. Nothing deleted.";

            var plc = FindPlcSoftware(session.Project, plcName);
            var onlyTable = string.IsNullOrWhiteSpace(tableName) ? null : RequireTagTable(plc, tableName!);

            var results = new List<string>();
            foreach (var name in names)
            {
                try
                {
                    var tag = onlyTable != null ? onlyTable.Tags.Find(name) : FindTagInAllTables(plc.TagTableGroup, name);
                    if (tag == null)
                    {
                        results.Add($"ERROR on '{name}': tag not found" + (onlyTable != null ? $" in table '{onlyTable.Name}'." : "."));
                        continue;
                    }
                    tag.Delete();
                    results.Add($"OK: deleted {name}");
                }
                catch (Exception ex)
                {
                    results.Add($"ERROR on '{name}': {ex.GetType().Name}: {ex.Message}");
                }
            }
            return string.Join("\n", results);
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }
}
