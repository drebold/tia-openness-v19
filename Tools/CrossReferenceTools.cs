using System.ComponentModel;
using ModelContextProtocol.Server;
using Siemens.Engineering;
using Siemens.Engineering.CrossReference;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.Tags;
using Siemens.Engineering.SW.Types;
using static TiaOpennessMcp.Tools.PlcLookup;

namespace TiaOpennessMcp.Tools;

[McpServerToolType]
public static class CrossReferenceTools
{
    [McpServerTool, Description(
        "Returns cross-references (where objects are used / what they use) for a block, a block folder, or " +
        "every block in the PLC. Pass the exact name of a PLC tag, system constant or user data type as " +
        "'tagName' (no scope) to query it directly and fast; any other name falls back to scanning blocks. Each line is: source object, referenced object, access (Read/Write/Call/...), " +
        "reference type (Uses/UsedBy/...) and location (e.g. block/network). Use 'tagName' to restrict the " +
        "output to one tag, block, or other named object, e.g. to find everywhere a tag is read or written.")]
    public static string GetCrossReferences(
        TiaSession session,
        [Description("Name of a block (e.g. 'FC1') or block folder (e.g. '40 Lane 1') to query; omit to visit every block in the PLC (slow on large projects)")] string? scopeName = null,
        [Description("Optional object name to filter on (tag, block, DB member...); case-insensitive, matches the source or referenced object's name")] string? tagName = null,
        [Description("'All', 'WithReferences' (default), 'WithoutReferences' or 'Unused'")] string filter = "WithReferences",
        [Description("Maximum number of result lines (default 500)")] int maxResults = 500,
        [Description("Stop visiting further blocks after this many seconds and report partial results (default 40, to stay under the MCP request timeout)")] int timeBudgetSeconds = 40,
        [Description("Optional PLC device name")] string? plcName = null)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);

            // The service is only available on individual blocks — not on PlcSoftware, tag tables or
            // the block/tag/type groups — so a whole-PLC query has to visit every block.
            var providers = new List<(string Label, IEngineeringServiceProvider Provider)>();
            if (scopeName != null)
            {
                var block = FindBlock(plc.BlockGroup, scopeName);
                if (block != null)
                {
                    providers.Add((block.Name, block));
                }
                else
                {
                    var folder = FindBlockFolder(plc.BlockGroup, scopeName)
                        ?? throw new InvalidOperationException(
                            $"No block or block folder named '{scopeName}' found. Tag tables don't support " +
                            "cross-references individually; omit scopeName and use tagName to find where a tag is used.");
                    foreach (var b in AllBlocks(folder))
                        providers.Add((b.Name, b));
                }
            }
            else
            {
                // PlcTag, PlcSystemConstant and PlcUserDataType expose the service directly, so a named
                // tag/type can be queried without scanning every block. The source object then IS the
                // tag, so no name filter is needed.
                var direct = tagName != null ? FindTagLike(plc, tagName) : null;
                if (direct != null)
                {
                    providers.Add((tagName!, direct));
                    tagName = null;
                }
                else
                {
                    foreach (var b in AllBlocks(plc.BlockGroup))
                        providers.Add((b.Name, b));
                }
            }

            var crossRefFilter = filter.ToLowerInvariant() switch
            {
                "all" => CrossReferenceFilter.AllObjects,
                "withreferences" => CrossReferenceFilter.ObjectsWithReferences,
                "withoutreferences" => CrossReferenceFilter.ObjectsWithoutReferences,
                "unused" => CrossReferenceFilter.UnusedObjects,
                _ => throw new ArgumentException("filter must be All, WithReferences, WithoutReferences or Unused.")
            };

            var lines = new List<string>();
            var unsupported = new List<string>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int visited = 0;
            foreach (var (label, provider) in providers)
            {
                if (lines.Count >= maxResults) break;
                if (clock.Elapsed.TotalSeconds >= timeBudgetSeconds) break;
                visited++;
                var service = provider.GetService<CrossReferenceService>();
                if (service == null)
                {
                    unsupported.Add(label);
                    continue;
                }
                var result = service.GetCrossReferences(crossRefFilter);
                foreach (SourceObject source in result.Sources)
                    CollectCrossReferences(source, tagName, maxResults, lines);
            }

            if (unsupported.Count == providers.Count)
                throw new InvalidOperationException(
                    $"'{scopeName ?? plc.Name}' does not provide cross-reference information.");

            var notes = new List<string>();
            if (lines.Count >= maxResults) notes.Add($"truncated at {maxResults} lines");
            if (visited < providers.Count && lines.Count < maxResults)
                notes.Add($"time budget of {timeBudgetSeconds}s reached after {visited} of {providers.Count} blocks " +
                          "- narrow scopeName to a block folder, or raise timeBudgetSeconds");
            notes.Add($"queried {visited} block(s) in {clock.Elapsed.TotalSeconds:F1}s");

            var text = lines.Count == 0 ? "No cross-references found." : string.Join("\n", lines);
            return text + "\n(" + string.Join("; ", notes) + ")";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    private static IEngineeringServiceProvider? FindTagLike(PlcSoftware plc, string name)
    {
        return (IEngineeringServiceProvider?)FindInTagTables(plc.TagTableGroup, name)
            ?? FindUserDataType(plc.TypeGroup, name);
    }

    private static IEngineeringServiceProvider? FindInTagTables(PlcTagTableGroup group, string name)
    {
        foreach (PlcTagTable table in group.TagTables)
        {
            var tag = table.Tags.Find(name);
            if (tag != null) return tag;
            var constant = table.SystemConstants.Find(name);
            if (constant != null) return constant;
        }
        foreach (PlcTagTableUserGroup sub in group.Groups)
        {
            var found = FindInTagTables(sub, name);
            if (found != null) return found;
        }
        return null;
    }

    private static PlcType? FindUserDataType(PlcTypeGroup group, string name)
    {
        var type = group.Types.Find(name);
        if (type != null) return type;
        foreach (PlcTypeUserGroup sub in group.Groups)
        {
            type = FindUserDataType(sub, name);
            if (type != null) return type;
        }
        return null;
    }

    private static PlcBlockGroup? FindBlockFolder(PlcBlockGroup group, string name)
    {
        foreach (PlcBlockUserGroup sub in group.Groups)
        {
            if (sub.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return sub;
            var found = FindBlockFolder(sub, name);
            if (found != null) return found;
        }
        return null;
    }

    private static IEnumerable<PlcBlock> AllBlocks(PlcBlockGroup group)
    {
        foreach (PlcBlock block in group.Blocks)
            yield return block;
        foreach (PlcBlockUserGroup sub in group.Groups)
            foreach (var block in AllBlocks(sub))
                yield return block;
    }

    private static void CollectCrossReferences(SourceObject source, string? nameFilter, int max, List<string> lines)
    {
        if (lines.Count >= max) return;

        bool sourceMatches = nameFilter == null ||
            source.Name.Equals(nameFilter, StringComparison.OrdinalIgnoreCase);

        foreach (ReferenceObject reference in source.References)
        {
            bool referenceMatches = nameFilter == null || sourceMatches ||
                reference.Name.Equals(nameFilter, StringComparison.OrdinalIgnoreCase);
            if (!referenceMatches) continue;

            if (!reference.Locations.Any())
            {
                lines.Add($"{source.Name}\t{reference.Name}\t{reference.TypeName}");
                if (lines.Count >= max) return;
                continue;
            }

            foreach (Location loc in reference.Locations)
            {
                lines.Add($"{source.Name}\t{reference.Name}\t{reference.TypeName}\t" +
                          $"Access={loc.Access}\t{loc.ReferenceType}\t{loc.ReferenceLocation}");
                if (lines.Count >= max) return;
            }
        }

        foreach (SourceObject child in source.Children)
            CollectCrossReferences(child, nameFilter, max, lines);
    }
}
