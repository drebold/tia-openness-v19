using System.ComponentModel;
using ModelContextProtocol.Server;
using Siemens.Engineering;
using Siemens.Engineering.VersionControl;
using static TiaOpennessMcp.Tools.PlcLookup;

namespace TiaOpennessMcp.Tools;

/// <summary>
/// Version Control Interface (VCI): links project objects to files in a workspace folder (typically under Git/SVN)
/// and syncs the two. Openness manages groups, workspaces, mappings and the sync; it runs no source-control commands.
/// </summary>
[McpServerToolType]
public static class VciTools
{
    [McpServerTool, Description(
        "Lists the VCI (Version Control Interface) structure of the open project: user groups, workspaces (root folder, " +
        "language) and, per workspace, its mappings (relative file path -> linked project object). Read-only. " +
        "Use vci_status for the sync state of each mapping. Indentation shows the group nesting.")]
    public static string VciList(
        TiaSession session,
        [Description("Only this workspace (name). Optional; default all workspaces.")] string? workspaceName = null,
        [Description("Maximum mappings listed per workspace (default 200)")] int maxMappings = 200)
    {
        try
        {
            var vci = GetVci(session.Project);
            var lines = new List<string>();
            var workspaces = 0;
            ListGroup(vci.WorkspaceGroup, 0, workspaceName, maxMappings, lines, ref workspaces);
            if (workspaces == 0)
                return workspaceName == null
                    ? "No VCI workspaces in this project."
                    : $"No VCI workspace '{workspaceName}'. Available: {AvailableWorkspaces(vci)}";
            return string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    [McpServerTool, Description(
        "Reads the VCI sync state of every mapping in a workspace (or all workspaces): CompareState (Equal, Unequal, " +
        "Unknown, WorkspaceFileMissing) and, when different, which side changed (ProjectObjectChanged / " +
        "WorkspaceFileChanged). Read-only unless refresh is true; refresh only recalculates mappings that are Unknown " +
        "(TIA rejects it for any other state). Lines are: state, details, relative path, linked object, workspace.")]
    public static string VciStatus(
        TiaSession session,
        [Description("Only this workspace (name). Optional; default all workspaces.")] string? workspaceName = null,
        [Description("Recalculate mappings whose state is Unknown (UpdateStatus). Default false.")] bool refresh = false,
        [Description("Also list mappings that are Equal (default false: only differences and unknowns, plus a count)")] bool includeEqual = false,
        [Description("Maximum result lines (default 500)")] int maxResults = 500,
        [Description("Stop reading further mappings after this many seconds and report partial results (default 40, to stay under the MCP request timeout). TIA compares file against project per mapping, which takes seconds for big blocks.")] int timeBudgetSeconds = 40)
    {
        try
        {
            var vci = GetVci(session.Project);
            var lines = new List<string>();
            var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var truncated = false;
            var workspaces = 0;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var scanned = 0;
            var total = 0;
            var outOfTime = false;

            foreach (var (path, ws) in AllWorkspaces(vci.WorkspaceGroup))
            {
                if (workspaceName != null && !ws.Name.Equals(workspaceName, StringComparison.OrdinalIgnoreCase)) continue;
                workspaces++;
                foreach (WorkspaceMapping mapping in ws.Mappings)
                {
                    total++;
                    if (outOfTime || clock.Elapsed.TotalSeconds >= timeBudgetSeconds) { outOfTime = true; continue; }
                    scanned++;
                    var (state, details) = ReadState(mapping, refresh);
                    counts[state] = counts.TryGetValue(state, out var n) ? n + 1 : 1;
                    if (state == "Equal" && !includeEqual) continue;
                    if (lines.Count >= maxResults) { truncated = true; continue; }
                    lines.Add($"{state}\t{details}\t{OneLine(SafeRelPath(mapping))}\t{OneLine(DescribeLinked(mapping))}\t[{path}{ws.Name}]");
                }
            }

            if (workspaces == 0)
                return workspaceName == null
                    ? "No VCI workspaces in this project."
                    : $"No VCI workspace '{workspaceName}'. Available: {AvailableWorkspaces(vci)}";

            var summary = counts.Count == 0 ? "no mappings" : string.Join(", ", counts.Select(kv => $"{kv.Key}={kv.Value}"));
            var body = lines.Count == 0 ? "Nothing to report." : string.Join("\n", lines);
            return body + $"\n({summary}{(truncated ? $"; truncated at {maxResults} lines" : "")})" +
                (outOfTime ? $"\nTIME BUDGET of {timeBudgetSeconds}s reached: read {scanned} of {total} mappings. Narrow with workspaceName or raise timeBudgetSeconds." : "");
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    [McpServerTool, Description(
        "Creates a VCI workspace: a named link between the project and a folder on disk (usually a Git/SVN working " +
        "copy). Optionally inside a VCI user group (created if missing). The root folder is not created by this tool. " +
        "The workspace starts with no mappings; add them with vci_map_objects. The language is the workspace " +
        "language (a culture such as 'en-US'); leave it out for TIA's default.")]
    public static string VciCreateWorkspace(
        TiaSession session,
        [Description("Workspace name")] string name,
        [Description("Root folder of the workspace on disk, e.g. 'C:\\Repos\\Plant\\src'")] string rootPath,
        [Description("Workspace language as a culture name, e.g. 'en-US'. Optional.")] string? language = null,
        [Description("VCI user group to create it in, nested with '/' (e.g. 'Plant/PLC1'); created if missing. Optional; default the top level.")] string? groupPath = null)
    {
        try
        {
            var vci = GetVci(session.Project);
            if (AllWorkspaces(vci.WorkspaceGroup).Any(w => w.Workspace.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"A VCI workspace named '{name}' already exists.");

            var notes = new List<string>();
            WorkspaceGroup group = vci.WorkspaceGroup;
            foreach (var segment in (groupPath ?? "").Split('/').Select(s => s.Trim()).Where(s => s.Length > 0))
            {
                var sub = group.Groups.Find(segment);
                if (sub == null)
                {
                    sub = group.Groups.Create(segment);
                    notes.Add($"created group '{segment}'");
                }
                group = sub;
            }

            var root = new DirectoryInfo(rootPath);
            if (!root.Exists) notes.Add("root folder does not exist yet");

            var ws = string.IsNullOrWhiteSpace(language)
                ? group.Workspaces.Create(name, root)
                : group.Workspaces.Create(name, root, System.Globalization.CultureInfo.GetCultureInfo(language!));

            return $"Created workspace '{ws.Name}' root={ws.RootPath?.FullName} language={ws.WorkspaceLanguage?.Name}" +
                   (notes.Count > 0 ? " (" + string.Join("; ", notes) + ")" : "");
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    [McpServerTool, Description(
        "Maps project objects to files in a VCI workspace so they can be synced with vci_sync. kind is Block, TagTable " +
        "or Type (PLC data type). names is a comma-separated list, or '*' for every object of that kind in the PLC. " +
        "The file path inside the workspace mirrors the project folder structure, like the existing mappings: " +
        "'\\<folders>\\<name>.xml' (tag tables under 'PLC tags', types under 'PLC data types' unless folderPrefix says " +
        "otherwise). Objects already mapped in this workspace are skipped. One result line per object; one failure " +
        "does not stop the rest. The mapping's initial state is reported; TIA may or may not write the file at once.")]
    public static string VciMapObjects(
        TiaSession session,
        [Description("Workspace name (see vci_list)")] string workspaceName,
        [Description("Block, TagTable or Type")] string kind,
        [Description("Comma-separated object names, or '*' for all of that kind in the PLC")] string names,
        [Description("PLC device name. Optional if the project has one PLC.")] string? plcName = null,
        [Description("Folder in the workspace to put the files under. Default: none for blocks, 'PLC tags' for tag tables, 'PLC data types' for types. Pass '' to use none.")] string? folderPrefix = null,
        [Description("File extension (default '.xml')")] string extension = ".xml",
        [Description("Safety limit for '*' (default 500)")] int maxObjects = 500)
    {
        try
        {
            var vci = GetVci(session.Project);
            var ws = RequireWorkspace(vci, workspaceName);
            var plc = FindPlcSoftware(session.Project, plcName);

            var k = kind.Trim().ToLowerInvariant();
            var prefix = folderPrefix ?? (k switch { "tagtable" => "PLC tags", "type" => "PLC data types", _ => "" });
            var all = k switch
            {
                "block" => CollectBlocks(plc.BlockGroup, new List<string>()).ToList(),
                "tagtable" => CollectTagTables(plc.TagTableGroup, new List<string>()).ToList(),
                "type" => CollectTypes(plc.TypeGroup, new List<string>()).ToList(),
                _ => throw new InvalidOperationException($"Unknown kind '{kind}'. Use Block, TagTable or Type.")
            };

            var wanted = new List<(IEngineeringObject Obj, string Name, string[] Folders)>();
            var lines = new List<string>();
            if (names.Trim() == "*")
            {
                if (all.Count > maxObjects)
                    throw new InvalidOperationException($"'*' matches {all.Count} objects, over maxObjects={maxObjects}. Raise maxObjects or list names.");
                wanted.AddRange(all);
            }
            else
            {
                foreach (var n in names.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0))
                {
                    var hits = all.Where(o => o.Name.Equals(n, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (hits.Count == 0) lines.Add($"ERROR\t{n}\tnot found ({kind})");
                    else wanted.AddRange(hits);
                }
            }

            var invalid = Path.GetInvalidFileNameChars();
            foreach (var (obj, name, folders) in wanted)
            {
                try
                {
                    if (ws.Mappings.Find(obj) != null)
                    {
                        lines.Add($"SKIP\t{name}\talready mapped in '{ws.Name}'");
                        continue;
                    }
                    var segments = new List<string>();
                    if (prefix.Length > 0) segments.AddRange(prefix.Split('/', '\\').Where(s => s.Length > 0));
                    segments.AddRange(folders);
                    var file = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()) + extension;
                    var rel = "\\" + string.Join("\\", segments.Append(file));
                    var mapping = ws.Mappings.Create(rel, obj);
                    var (state, details) = ReadState(mapping, false);
                    lines.Add($"OK\t{rel}\t{state} {details}".TrimEnd());
                }
                catch (Exception ex)
                {
                    lines.Add($"ERROR\t{name}\t{OneLine(ex.InnerException?.Message ?? ex.Message)}");
                }
            }

            return string.Join("\n", lines) + $"\n({lines.Count(l => l.StartsWith("OK"))} mapped in workspace '{ws.Name}')";
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    [McpServerTool, Description(
        "Syncs VCI mappings between the project and the workspace files. direction is ProjectToWorkspace (write the " +
        "project's objects to the files) or WorkspaceToProject (apply the files to the project objects). Only mappings " +
        "that differ are synced; Equal ones are skipped. A mapping whose changed side is the opposite of the direction " +
        "(e.g. WorkspaceToProject but the project object changed) is skipped, since the sync would discard those " +
        "changes, unless force is true. Unknown mappings are skipped unless they are recalculated (refresh; on by default only when pathContains is " +
        "given, because recalculating compares file and project per mapping and takes seconds for big blocks). " +
        "An unfiltered call scans every mapping and stops at timeBudgetSeconds, reporting how many it reached. " +
        "dryRun lists what would be synced. After WorkspaceToProject the changed blocks need a compile. " +
        "Line format: result, relative path, state before -> after.")]
    public static string VciSync(
        TiaSession session,
        [Description("Workspace name (see vci_list)")] string workspaceName,
        [Description("ProjectToWorkspace or WorkspaceToProject")] string direction,
        [Description("Only mappings whose relative path contains this text (case-insensitive), e.g. a block name or folder. Optional.")] string? pathContains = null,
        [Description("Sync even when the opposite side has the change (overwrites those changes). Default false.")] bool force = false,
        [Description("Only report what would be synced. Default false.")] bool dryRun = false,
        [Description("Maximum result lines (default 500)")] int maxResults = 500,
        [Description("Recalculate Unknown mappings before syncing. Default: true when pathContains is given, otherwise false (Unknown ones are then skipped).")] bool? refresh = null,
        [Description("Stop after this many seconds and report how many mappings were reached (default 40, to stay under the MCP request timeout). Re-run with pathContains to continue.")] int timeBudgetSeconds = 40)
    {
        try
        {
            var doRefresh = refresh ?? (pathContains != null);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var scanned = 0;
            var total = 0;
            var outOfTime = false;
            if (!Enum.TryParse<SynchronizationMode>(direction.Trim(), true, out var mode) || !Enum.IsDefined(typeof(SynchronizationMode), mode))
                throw new InvalidOperationException("direction must be ProjectToWorkspace or WorkspaceToProject.");

            var vci = GetVci(session.Project);
            var ws = RequireWorkspace(vci, workspaceName);
            var lines = new List<string>();
            var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var truncated = false;
            void Add(string result, string line)
            {
                counts[result] = counts.TryGetValue(result, out var n) ? n + 1 : 1;
                if (result == "EQUAL") return;
                if (lines.Count >= maxResults) { truncated = true; return; }
                lines.Add(line);
            }

            var wantedSide = mode == SynchronizationMode.WorkspaceToProject ? "WorkspaceFileChanged" : "ProjectObjectChanged";
            foreach (WorkspaceMapping mapping in ws.Mappings)
            {
                var rel = SafeRelPath(mapping);
                if (pathContains != null && rel.IndexOf(pathContains, StringComparison.OrdinalIgnoreCase) < 0) continue;
                total++;
                if (outOfTime || clock.Elapsed.TotalSeconds >= timeBudgetSeconds) { outOfTime = true; continue; }
                scanned++;
                try
                {
                    var (state, details) = ReadState(mapping, doRefresh);
                    if (state == "Equal") { Add("EQUAL", ""); continue; }
                    if (state == "Unknown" || state == "NoStatusService")
                    {
                        Add("SKIP", $"SKIP\t{OneLine(rel)}\t{state} {details}{(doRefresh ? "" : " (not recalculated; use pathContains or refresh=true)")}");
                        continue;
                    }
                    var missing = state == "WorkspaceFileMissing";
                    if (!force)
                    {
                        if (missing && mode == SynchronizationMode.WorkspaceToProject)
                        {
                            Add("SKIP", $"SKIP\t{OneLine(rel)}\tworkspace file is missing; WorkspaceToProject has nothing to apply (use ProjectToWorkspace to write it)");
                            continue;
                        }
                        if (!missing && details != wantedSide && details != "None")
                        {
                            Add("SKIP", $"SKIP\t{OneLine(rel)}\t{details}: this sync would discard it (use force to overwrite)");
                            continue;
                        }
                    }
                    if (dryRun)
                    {
                        Add("WOULD_SYNC", $"WOULD_SYNC\t{OneLine(rel)}\t{state} {details}");
                        continue;
                    }
                    var status = mapping.GetService<IndividualObjectSynchronizationStatus>();
                    status.Synchronize(mode);
                    var (after, afterDetails) = ReadState(mapping, false);
                    Add(after == "Equal" ? "SYNCED" : "SYNCED_NOT_EQUAL",
                        $"{(after == "Equal" ? "SYNCED" : "SYNCED_NOT_EQUAL")}\t{OneLine(rel)}\t{state} {details} -> {after} {afterDetails}".TrimEnd());
                }
                catch (Exception ex)
                {
                    Add("ERROR", $"ERROR\t{OneLine(rel)}\t{OneLine(ex.InnerException?.Message ?? ex.Message)}");
                }
            }

            var summary = counts.Count == 0 ? "no mappings matched" : string.Join(", ", counts.Select(kv => $"{kv.Key}={kv.Value}"));
            var body = lines.Count == 0 ? "Nothing to sync." : string.Join("\n", lines);
            return body + $"\n({mode} in '{ws.Name}': {summary}{(truncated ? $"; truncated at {maxResults} lines" : "")})" +
                (outOfTime ? $"\nTIME BUDGET of {timeBudgetSeconds}s reached: handled {scanned} of {total} matching mappings. Narrow with pathContains, or raise timeBudgetSeconds." : "");
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    [McpServerTool, Description(
        "Removes VCI mappings or a whole workspace from the project. With relativePath, deletes that one mapping. " +
        "With deleteWorkspace=true and no relativePath, deletes the workspace and all its mappings. This only removes " +
        "the link in the project; the Openness docs do not say that files on disk are deleted, so check the folder " +
        "if that matters. Project objects are never deleted.")]
    public static string VciDelete(
        TiaSession session,
        [Description("Workspace name")] string workspaceName,
        [Description("Relative path of the mapping to delete, as shown by vci_list. Optional.")] string? relativePath = null,
        [Description("Delete the whole workspace (only when relativePath is not given). Default false.")] bool deleteWorkspace = false)
    {
        try
        {
            var vci = GetVci(session.Project);
            var ws = RequireWorkspace(vci, workspaceName);
            if (relativePath != null)
            {
                var wanted = relativePath.Trim().TrimStart('\\', '/');
                var hits = ws.Mappings.Cast<WorkspaceMapping>()
                    .Where(m => SafeRelPath(m).TrimStart('\\', '/').Equals(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
                if (hits.Count != 1)
                    throw new InvalidOperationException(hits.Count == 0
                        ? $"No mapping '{relativePath}' in workspace '{ws.Name}'."
                        : $"{hits.Count} mappings match '{relativePath}'.");
                hits[0].Delete();
                return $"Deleted mapping '{relativePath}' from workspace '{ws.Name}'.";
            }
            if (!deleteWorkspace)
                throw new InvalidOperationException("Give relativePath to delete one mapping, or deleteWorkspace=true to delete the whole workspace.");
            var count = ws.Mappings.Count;
            var name = ws.Name;
            ws.Delete();
            return $"Deleted workspace '{name}' with {count} mapping(s).";
        }
        catch (Exception ex)
        {
            return ErrorText(ex);
        }
    }

    // ---------------------------------------------------------------- helpers

    private static IEnumerable<(IEngineeringObject Obj, string Name, string[] Folders)> CollectBlocks(
        Siemens.Engineering.SW.Blocks.PlcBlockGroup group, List<string> path)
    {
        foreach (Siemens.Engineering.SW.Blocks.PlcBlock b in group.Blocks)
            yield return (b, b.Name, path.ToArray());
        foreach (Siemens.Engineering.SW.Blocks.PlcBlockUserGroup sub in group.Groups)
            foreach (var x in CollectBlocks(sub, new List<string>(path) { sub.Name }))
                yield return x;
    }

    private static IEnumerable<(IEngineeringObject Obj, string Name, string[] Folders)> CollectTagTables(
        Siemens.Engineering.SW.Tags.PlcTagTableGroup group, List<string> path)
    {
        foreach (Siemens.Engineering.SW.Tags.PlcTagTable t in group.TagTables)
            yield return (t, t.Name, path.ToArray());
        foreach (Siemens.Engineering.SW.Tags.PlcTagTableUserGroup sub in group.Groups)
            foreach (var x in CollectTagTables(sub, new List<string>(path) { sub.Name }))
                yield return x;
    }

    private static IEnumerable<(IEngineeringObject Obj, string Name, string[] Folders)> CollectTypes(
        Siemens.Engineering.SW.Types.PlcTypeGroup group, List<string> path)
    {
        foreach (Siemens.Engineering.SW.Types.PlcType t in group.Types)
            yield return (t, t.Name, path.ToArray());
        foreach (Siemens.Engineering.SW.Types.PlcTypeUserGroup sub in group.Groups)
            foreach (var x in CollectTypes(sub, new List<string>(path) { sub.Name }))
                yield return x;
    }

    internal static VersionControlInterface GetVci(Project project) =>
        project.GetService<VersionControlInterface>()
        ?? throw new InvalidOperationException("This project has no Version Control Interface service.");

    private static void ListGroup(WorkspaceGroup group, int depth, string? only, int maxMappings, List<string> lines, ref int workspaces)
    {
        var pad = new string(' ', depth * 2);
        foreach (Workspace ws in group.Workspaces)
        {
            if (only != null && !ws.Name.Equals(only, StringComparison.OrdinalIgnoreCase)) continue;
            workspaces++;
            string root;
            try { root = ws.RootPath?.FullName ?? "(none)"; } catch (Exception ex) { root = "(unreadable: " + ex.Message + ")"; }
            string lang;
            try { lang = ws.WorkspaceLanguage?.Name ?? "(none)"; } catch { lang = "(unreadable)"; }
            lines.Add($"{pad}Workspace '{ws.Name}' root={root} language={lang} mappings={ws.Mappings.Count}");
            var shown = 0;
            foreach (WorkspaceMapping m in ws.Mappings)
            {
                if (shown++ >= maxMappings) { lines.Add($"{pad}  ... {ws.Mappings.Count - maxMappings} more"); break; }
                lines.Add($"{pad}  {OneLine(SafeRelPath(m))}  ->  {OneLine(DescribeLinked(m))}");
            }
        }
        foreach (WorkspaceUserGroup sub in group.Groups)
        {
            lines.Add($"{pad}Group '{sub.Name}'");
            ListGroup(sub, depth + 1, only, maxMappings, lines, ref workspaces);
        }
    }

    internal static IEnumerable<(string Path, Workspace Workspace)> AllWorkspaces(WorkspaceGroup group, string path = "")
    {
        foreach (Workspace ws in group.Workspaces)
            yield return (path, ws);
        foreach (WorkspaceUserGroup sub in group.Groups)
            foreach (var inner in AllWorkspaces(sub, path + sub.Name + "/"))
                yield return inner;
    }

    internal static string AvailableWorkspaces(VersionControlInterface vci)
    {
        var all = AllWorkspaces(vci.WorkspaceGroup).Select(w => w.Path + w.Workspace.Name).ToList();
        return all.Count == 0 ? "(none)" : string.Join(", ", all);
    }

    private static string SafeRelPath(WorkspaceMapping m)
    {
        try { return m.RelativeWorkspacePath; } catch (Exception ex) { return "(unreadable: " + ex.Message + ")"; }
    }

    /// <summary>
    /// Reads CompareState + details. With refresh, a mapping whose state is Unknown gets UpdateStatus() and is read
    /// again; TIA rejects UpdateStatus() for any other state. A mapping whose status cannot be read at all
    /// (never initialised) is reported as Unknown with the reason.
    /// </summary>
    internal static (string State, string Details) ReadState(WorkspaceMapping mapping, bool refresh)
    {
        try
        {
            var status = mapping.GetService<IndividualObjectSynchronizationStatus>();
            if (status == null) return ("NoStatusService", "");
            var r = status.GetStatus();
            if (refresh && r.CompareState == CompareState.Unknown)
            {
                status.UpdateStatus();
                r = status.GetStatus();
            }
            return (r.CompareState.ToString(), r.IndividualObjectCompareDetails.ToString());
        }
        catch (Exception ex)
        {
            return ("Unknown", "status unavailable: " + OneLine(ex.InnerException?.Message ?? ex.Message));
        }
    }

    internal static Workspace RequireWorkspace(VersionControlInterface vci, string name)
    {
        var matches = AllWorkspaces(vci.WorkspaceGroup)
            .Where(w => w.Workspace.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 1) return matches[0].Workspace;
        if (matches.Count > 1)
            throw new InvalidOperationException($"{matches.Count} workspaces are named '{name}': " +
                string.Join(", ", matches.Select(m => m.Path + m.Workspace.Name)));
        throw new InvalidOperationException($"No VCI workspace '{name}'. Available: {AvailableWorkspaces(vci)}");
    }

    /// <summary>Type and project path of the object a mapping points at, e.g. 'PlcBlock PLC_1/Program blocks/Main'.</summary>
    internal static string DescribeLinked(WorkspaceMapping mapping)
    {
        try
        {
            return DescribeObject(mapping.LinkedProjectObject);
        }
        catch (Exception ex)
        {
            return "(linked object unavailable: " + (ex.InnerException?.Message ?? ex.Message) + ")";
        }
    }

    internal static string DescribeObject(IEngineeringObject? obj)
    {
        if (obj == null) return "(none)";
        var parts = new List<string>();
        IEngineeringObject? cur = obj;
        for (var guard = 0; cur != null && guard < 30 && cur is not Project; guard++)
        {
            try
            {
                if (cur.GetAttribute("Name") is string name && name.Length > 0)
                    parts.Insert(0, name);
            }
            catch
            {
                // Objects without a Name attribute contribute nothing to the path.
            }
            cur = cur.Parent;
        }
        return $"{obj.GetType().Name} {string.Join("/", parts)}";
    }
}
