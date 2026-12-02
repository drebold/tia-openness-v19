using System.ComponentModel;
using ModelContextProtocol.Server;
using Siemens.Engineering;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Tags;
using static TiaOpennessMcp.Tools.PlcLookup;

namespace TiaOpennessMcp.Tools;

/// <summary>User constants (editable) and system constants (read-only, e.g. hardware identifiers) in PLC tag tables.</summary>
[McpServerToolType]
public static class ConstantTools
{
    [McpServerTool, Description(
        "Lists PLC constants as tab-separated lines: kind (User/System), table, name, data type, value and comment. " +
        "User constants are editable; system constants are created by TIA (hardware identifiers such as " +
        "'Local~DI_16x24VDC_1', or 'Local1~...' on a redundant CPU) and are read-only. Searches every tag table unless " +
        "tableName is given. filter matches name, value or data type, so filter='Hw_SubModule' lists module hardware IDs.")]
    public static string ListConstants(
        TiaSession session,
        [Description("Optional tag table to list. Omit to list every table")] string? tableName = null,
        [Description("Include system constants (default false: user constants only)")] bool includeSystem = false,
        [Description("Optional case-insensitive substring the constant name, value or data type must contain")] string? filter = null,
        [Description("Maximum number of constants to return (default 500)")] int maxResults = 500,
        [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            var language = session.Project.LanguageSettings.EditingLanguage;
            var tables = TablesToList(plc, tableName);

            bool Matches(params string?[] fields) =>
                string.IsNullOrEmpty(filter) ||
                fields.Any(f => (f ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);

            var lines = new List<string> { "Kind\tTable\tName\tDataType\tValue\tComment" };
            var matched = 0;
            foreach (var (folder, table) in tables)
            {
                foreach (PlcUserConstant c in table.UserConstants)
                {
                    if (!Matches(c.Name, c.Value, c.DataTypeName)) continue;
                    if (++matched <= maxResults)
                        lines.Add($"User\t{folder}{table.Name}\t{c.Name}\t{c.DataTypeName}\t{c.Value}\t{OneLine(GetText(c.Comment, language))}");
                }
                if (!includeSystem) continue;
                foreach (PlcSystemConstant c in table.SystemConstants)
                {
                    if (!Matches(c.Name, c.Value, c.DataTypeName)) continue;
                    if (++matched <= maxResults)
                        lines.Add($"System\t{folder}{table.Name}\t{c.Name}\t{c.DataTypeName}\t{c.Value}\t");
                }
            }

            if (matched == 0)
                return includeSystem ? "No constants found." : "No user constants found (set includeSystem for system constants).";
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
        "Creates user constants in an existing tag table. constantLines is one constant per line, pipe-delimited: " +
        "Name|DataType|Value|Comment, e.g. 'MaxMotors|Int|12|Number of motors'. Comment may be omitted. Constant names " +
        "share the PLC-wide namespace with tags. Returns one result line per input line.")]
    public static string AddUserConstants(
        TiaSession session,
        [Description("Name of the existing tag table to add the constants to")] string tableName,
        [Description("One constant per line: Name|DataType|Value|Comment")] string constantLines,
        [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            var table = RequireTagTable(plc, tableName);
            var languages = session.Project.LanguageSettings;

            var results = new List<string>();
            foreach (var rawLine in constantLines.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                var parts = line.Split('|');
                if (parts.Length < 3)
                {
                    results.Add($"ERROR: malformed line (need at least Name|DataType|Value): '{line}'");
                    continue;
                }
                var name = parts[0].Trim();
                try
                {
                    var constant = table.UserConstants.Create(name, parts[1].Trim(), parts[2].Trim());
                    var comment = parts.Length > 3 ? parts[3].Trim() : "";
                    if (comment.Length > 0)
                        SetText(constant.Comment, ResolveCommentLanguage(languages, "comment"), comment);
                    results.Add($"OK: {name}");
                }
                catch (Exception ex)
                {
                    results.Add($"ERROR on '{name}': {ex.GetType().Name}: {ex.Message}");
                }
            }
            return results.Count == 0 ? "ERROR: no constant lines given." : string.Join("\n", results);
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    private static readonly string[] EditKeys = { "name", "type", "value", "comment" };

    [McpServerTool, Description(
        "Edits user constants in bulk. constantLines is one constant per line: its current name, then only the fields " +
        "to change as key=value separated by '|', e.g. 'MaxMotors | value=16' or 'Speed_Max | name=SpeedMax | comment=rpm'. " +
        "Keys: name, type, value, comment (editing language), comment.<culture> (e.g. comment.de-DE). Renames are " +
        "applied last. System constants cannot be edited. TIA does not check value against the data type here (e.g. " +
        "'abc' for a Real is accepted and only fails at compile), so get the value right. Returns one result line per constant.")]
    public static string EditUserConstants(
        TiaSession session,
        [Description("One constant per line: CurrentName | key=value | key=value ...")] string constantLines,
        [Description("Optional tag table to look in. Omit to search every table")] string? tableName = null,
        [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            var onlyTable = string.IsNullOrWhiteSpace(tableName) ? null : RequireTagTable(plc, tableName!);
            var languages = session.Project.LanguageSettings;

            var results = new List<string>();
            foreach (var rawLine in constantLines.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                results.Add(EditOne(line, plc, onlyTable, languages));
            }
            return results.Count == 0 ? "ERROR: no constant lines given." : string.Join("\n", results);
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    private static string EditOne(string line, PlcSoftware plc, PlcTagTable? onlyTable, LanguageSettings languages)
    {
        var parts = line.Split('|');
        var name = parts[0].Trim();

        var fields = new List<KeyValuePair<string, string>>();
        foreach (var part in parts.Skip(1))
        {
            if (part.Trim().Length == 0) continue;
            var eq = part.IndexOf('=');
            if (eq < 0)
                return $"ERROR on '{name}': field '{part.Trim()}' is not key=value; nothing changed.";
            var key = part.Substring(0, eq).Trim().ToLowerInvariant();
            if (!EditKeys.Contains(key) && !key.StartsWith("comment."))
                return $"ERROR on '{name}': unknown key '{key}' (use {string.Join(", ", EditKeys)}, comment.<culture>); nothing changed.";
            fields.Add(new KeyValuePair<string, string>(key, part.Substring(eq + 1).Trim()));
        }
        if (fields.Count == 0)
            return $"ERROR on '{name}': no fields to change.";

        var constant = FindUserConstant(plc, onlyTable, name);
        if (constant == null)
            return $"ERROR on '{name}': user constant not found" + (onlyTable != null ? $" in table '{onlyTable.Name}'." : ".");

        var applied = new List<string>();
        var failed = new List<string>();
        foreach (var field in fields.OrderBy(f => f.Key == "name" ? 1 : 0))
        {
            try
            {
                switch (field.Key)
                {
                    case "name": constant.Name = field.Value; break;
                    case "type": constant.DataTypeName = field.Value; break;
                    case "value": constant.Value = field.Value; break;
                    default: SetText(constant.Comment, ResolveCommentLanguage(languages, field.Key), field.Value); break;
                }
                applied.Add(field.Key);
            }
            catch (Exception ex)
            {
                failed.Add($"{field.Key}: {ex.Message}");
            }
        }

        var label = applied.Contains("name") ? $"{name} -> {constant.Name}" : name;
        if (failed.Count == 0)
            return $"OK: {label} ({string.Join(", ", applied)})";
        var done = applied.Count > 0 ? $"applied {string.Join(", ", applied)}; " : "";
        return $"{(applied.Count > 0 ? "PARTIAL" : "ERROR")} on '{label}': {done}failed {string.Join("; ", failed)}";
    }

    [McpServerTool, Description(
        "Deletes user constants. constantNames is one name per line; confirmCount must equal the number of names, or " +
        "nothing is deleted. Blocks that use a deleted constant break, so check get_cross_references first. System " +
        "constants cannot be deleted. This cannot be undone.")]
    public static string DeleteUserConstants(
        TiaSession session,
        [Description("One user constant name per line")] string constantNames,
        [Description("Number of names in constantNames. Must match, or nothing is deleted")] int confirmCount,
        [Description("Optional tag table to look in. Omit to search every table")] string? tableName = null,
        [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null)
    {
        try
        {
            var names = constantNames.Split('\n').Select(n => n.Trim()).Where(n => n.Length > 0).ToList();
            if (names.Count == 0)
                return "ERROR: no constant names given.";
            if (names.Count != confirmCount)
                return $"ERROR: confirmCount is {confirmCount} but {names.Count} names were given. Nothing deleted.";

            var plc = FindPlcSoftware(session.Project, plcName);
            var onlyTable = string.IsNullOrWhiteSpace(tableName) ? null : RequireTagTable(plc, tableName!);

            var results = new List<string>();
            foreach (var name in names)
            {
                try
                {
                    var constant = FindUserConstant(plc, onlyTable, name);
                    if (constant == null)
                    {
                        results.Add($"ERROR on '{name}': user constant not found" + (onlyTable != null ? $" in table '{onlyTable.Name}'." : "."));
                        continue;
                    }
                    constant.Delete();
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

    private static PlcUserConstant? FindUserConstant(PlcSoftware plc, PlcTagTable? onlyTable, string name)
    {
        if (onlyTable != null)
            return onlyTable.UserConstants.Find(name);
        foreach (var (_, table) in AllTagTables(plc.TagTableGroup))
        {
            var constant = table.UserConstants.Find(name);
            if (constant != null) return constant;
        }
        return null;
    }
}
