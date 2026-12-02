using System.ComponentModel;
using ModelContextProtocol.Server;
using Siemens.Engineering;
using Siemens.Engineering.Compare;
using Siemens.Engineering.Library.MasterCopies;
using static TiaOpennessMcp.Tools.PlcLookup;

namespace TiaOpennessMcp.Tools;

[McpServerToolType]
public static class CompareTools
{
    [McpServerTool, Description(
        "Compares a PLC in the open project against a master copy in the project library (e.g. a PLC copied from a " +
        "reference project into the library) and lists only the differences. Read-only. The left side is the " +
        "project PLC, the right side is the master copy. Each line is: state, path, left name, right name, detail. " +
        "States: ObjectsDifferent (exists on both sides, content differs), RightMissing (only in the project PLC), " +
        "LeftMissing (only in the master copy). Parent folders that merely contain differences are not listed. " +
        "Block numbers can differ between the sides, so the left and right names are both shown. " +
        "Differences under 'System blocks' (STEP 7 Safety, compiler-generated blocks) are hidden by default " +
        "(excludeSystemBlocks); its 'Program resources' subfolder is always compared. LeftMissing objects have no " +
        "folder and cannot be filtered, so the output starts with a FLAG line when there are any, for manual review. " +
        "The master copy must contain a PLC device.")]
    public static string ComparePlcToMasterCopy(
        TiaSession session,
        [Description("Master copy to compare against: its name ('H system_1') or its folder path plus name ('S7-1500R/H system_1'). Leave the library root folder out.")] string masterCopy,
        [Description("Optional PLC device name in the project (default: the first PLC)")] string? plcName = null,
        [Description("Hide differences under the 'System blocks' folder (Safety, compiler-generated blocks), except its 'Program resources' subfolder, which is always compared (default true)")] bool excludeSystemBlocks = true,
        [Description("Also list objects that are identical (default false)")] bool includeIdentical = false,
        [Description("Maximum number of result lines (default 1000)")] int maxResults = 1000)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            var copy = FindMasterCopy(session.Project.ProjectLibrary.MasterCopyFolder, masterCopy);

            var result = plc.CompareTo(copy);

            var lines = new List<string>();
            var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var skipped = 0;
            var truncated = false;

            void Visit(CompareResultElement element, string parentPath)
            {
                var state = element.ComparisonResult.ToString();
                var left = element.LeftName ?? "";
                var right = element.RightName ?? "";
                var label = left.Length > 0 ? left : right;
                var path = parentPath.Length == 0 ? label : parentPath + "/" + label;

                // 'System blocks' is hidden except its 'Program resources' subfolder (timer/counter instance DBs,
                // GET/PUT DBs...), which holds real program differences and is always compared.
                var segs = path.Split('/');
                var systemIdx = Array.FindIndex(segs, s => s.Equals("System blocks", StringComparison.OrdinalIgnoreCase));
                var inSystemBlocks = systemIdx >= 0 &&
                    !(systemIdx + 1 < segs.Length &&
                      segs[systemIdx + 1].Equals("Program resources", StringComparison.OrdinalIgnoreCase));

                counts[state] = counts.TryGetValue(state, out var n) ? n + 1 : 1;

                // Folder roll-up states (FolderContentsDifferent / FolderContentsIdentical) only summarize their
                // children. A folder whose own state differs ("...OwnStateDifferent") is a real difference.
                var isRollUp = state == "FolderContentsDifferent" || state == "FolderContentsIdentical";
                var isIdentical = state == "ObjectsIdentical" || state == "FolderContentsIdentical";
                var isIrrelevant = state == "CompareIrrelevant";

                var wanted = !isRollUp && !isIrrelevant && (!isIdentical || includeIdentical);
                if (wanted)
                {
                    if (excludeSystemBlocks && inSystemBlocks)
                    {
                        skipped++;
                    }
                    else if (lines.Count >= maxResults)
                    {
                        truncated = true;
                    }
                    else
                    {
                        lines.Add($"{state}\t{OneLine(path)}\t{OneLine(left)}\t{OneLine(right)}\t{OneLine(element.DetailedInformation ?? "")}");
                    }
                }

                foreach (CompareResultElement child in element.Elements)
                    Visit(child, path);
            }

            Visit(result.RootElement, "");

            var summary = string.Join(", ", counts.Select(kv => $"{kv.Key}={kv.Value}"));
            var notes = new List<string>
            {
                $"left = PLC '{plc.Name}' in the project, right = master copy '{masterCopy}'",
                "all nodes: " + summary
            };
            if (skipped > 0) notes.Add($"{skipped} difference(s) under 'System blocks' hidden (Program resources is always compared)");
            if (truncated) notes.Add($"truncated at {maxResults} lines");

            var body = lines.Count == 0 ? "No differences found." : string.Join("\n", lines);

            // LeftMissing objects exist only in the master copy and have no folder in the compare tree, so they
            // can't be filtered by location. Flag them for manual review in TIA.
            counts.TryGetValue("LeftMissing", out var leftMissing);
            var flag = leftMissing > 0
                ? $"FLAG: {leftMissing} object(s) exist only in the master copy (LeftMissing); they are not filtered and should be reviewed in TIA.\n"
                : "";
            return flag + body + "\n(" + string.Join("; ", notes) + ")";
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    /// <summary>Finds a master copy by 'Name' (searched through all folders) or 'Folder/Sub/Name'.</summary>
    private static MasterCopy FindMasterCopy(MasterCopySystemFolder root, string spec)
    {
        var segments = spec.Split('/').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
        if (segments.Length == 0)
            throw new InvalidOperationException("masterCopy is empty.");

        var all = new List<(string Path, MasterCopy Copy)>();
        Collect(root.MasterCopies, root.Folders, "", all);

        var matches = all.Where(e => e.Path.Equals(string.Join("/", segments), StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0 && segments.Length == 1)
            matches = all.Where(e => e.Copy.Name.Equals(segments[0], StringComparison.OrdinalIgnoreCase)).ToList();

        if (matches.Count == 1) return matches[0].Copy;
        if (matches.Count > 1)
            throw new InvalidOperationException(
                $"{matches.Count} master copies match '{spec}': {string.Join(", ", matches.Select(m => m.Path))}. Pass the folder path too.");

        throw new InvalidOperationException(
            $"No master copy '{spec}' found. Available: " +
            (all.Count == 0 ? "(none)" : string.Join(", ", all.Select(e => e.Path))));
    }

    private static void Collect(
        MasterCopyComposition copies, MasterCopyUserFolderComposition folders, string path,
        List<(string, MasterCopy)> into)
    {
        foreach (MasterCopy copy in copies)
            into.Add((path.Length == 0 ? copy.Name : path + "/" + copy.Name, copy));
        foreach (MasterCopyUserFolder folder in folders)
            Collect(folder.MasterCopies, folder.Folders, path.Length == 0 ? folder.Name : path + "/" + folder.Name, into);
    }
}
