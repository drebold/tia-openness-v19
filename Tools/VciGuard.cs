using Siemens.Engineering;
using Siemens.Engineering.VersionControl;

namespace TiaOpennessMcp.Tools;

/// <summary>
/// Tools that replace an object (import with overwrite, or delete and re-import) break the object's VCI mapping.
/// This checks whether any of the objects about to be replaced is mapped in a VCI workspace and, if so, returns a
/// BLOCKED message that tells the caller to use vci_sync instead, or to ask the user and repeat the call with
/// allowBreakVci=true. It fails open: if VCI cannot be read, the tool proceeds as before.
/// </summary>
internal static class VciGuard
{
    private const int MaxListed = 5;

    /// <summary>
    /// When the project has VCI workspaces but this block is in none of them, returns a NOTE telling the caller to ask
    /// the user whether to add it before changing it (so the change can go through vci_sync). Null when there are no
    /// workspaces, the block is mapped, or VCI cannot be read. Advisory only: it never blocks a tool.
    /// </summary>
    /// <param name="afterwards">True when the block has already been replaced (import), so the wording is retrospective.</param>
    internal static string? UnmappedNote(Project project, IEngineeringObject? block, string blockName, bool afterwards)
    {
        if (block == null) return null;
        try
        {
            var vci = project.GetService<VersionControlInterface>();
            if (vci == null) return null;
            var workspaces = VciTools.AllWorkspaces(vci.WorkspaceGroup).Select(w => w.Workspace).ToList();
            if (workspaces.Count == 0) return null;
            if (workspaces.Any(ws => ws.Mappings.Find(block) != null)) return null;

            var names = string.Join(", ", workspaces.Select(w => $"'{w.Name}'"));
            return afterwards
                ? $"NOTE: block '{blockName}' is not mapped in any VCI workspace (this project has: {names}), so this import could not " +
                  $"keep a mapping. Ask the user whether to add it now (vci_map_objects kind=Block names={blockName}), so later edits can use vci_sync. Do not add it without asking."
                : $"NOTE: block '{blockName}' is not mapped in any VCI workspace (this project has: {names}). If you are going to change it, " +
                  $"first ask the user whether to add it to a workspace (vci_map_objects kind=Block names={blockName}), then edit its mapped file " +
                  "and use vci_sync instead of import_block_xml. Do not add it without asking.";
        }
        catch
        {
            return null;
        }
    }

    /// <returns>A BLOCKED message, or null when the tool may proceed.</returns>
    internal static string? Check(Project project, string action, IEnumerable<IEngineeringObject?> objects, bool allowBreakVci)
    {
        if (allowBreakVci) return null;

        var hits = new List<string>();
        try
        {
            var vci = project.GetService<VersionControlInterface>();
            if (vci == null) return null;
            var workspaces = VciTools.AllWorkspaces(vci.WorkspaceGroup).Select(w => w.Workspace).ToList();
            if (workspaces.Count == 0) return null;

            foreach (var obj in objects)
            {
                if (obj == null) continue;
                foreach (var ws in workspaces)
                {
                    var mapping = ws.Mappings.Find(obj);
                    if (mapping != null)
                        hits.Add($"{VciTools.DescribeObject(obj)} -> '{ws.Name}' {mapping.RelativeWorkspacePath}");
                }
            }
        }
        catch
        {
            return null;
        }

        if (hits.Count == 0) return null;

        var listed = string.Join("; ", hits.Take(MaxListed)) + (hits.Count > MaxListed ? $"; and {hits.Count - MaxListed} more" : "");
        return $"BLOCKED: {action} replaces {hits.Count} object(s) that are mapped in VCI ({listed}), which breaks their VCI mappings. " +
               "To keep the mapping, change the mapped file in the workspace folder and call vci_sync with direction WorkspaceToProject, " +
               "which updates the object in place; then compile. Ask the user whether to replace the object anyway, and only if they " +
               "agree repeat this call with allowBreakVci=true. Nothing was changed.";
    }
}
