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
