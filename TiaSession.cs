using Siemens.Engineering;

namespace TiaOpennessMcp;

/// <summary>
/// Holds the live connection to one TIA Portal instance (and its open project) for the MCP server.
/// Visible UI mode is used so you can watch what Claude is doing and intervene manually if needed.
/// The connection can be dropped with <see cref="Detach"/> and re-pointed at another instance with
/// <see cref="AttachToProcess"/>. If the user closes the attached TIA Portal, the Disposed event resets it.
/// </summary>
public class TiaSession
{
    private static readonly TimeSpan ProcessLookupTimeout = TimeSpan.FromSeconds(10);

    private readonly object _sync = new();
    private TiaPortal? _portal;
    private Project? _project;
    private int? _processId;

    public bool IsPortalOpen => _portal != null;
    public bool IsProjectOpen => _project != null;
    public int? ProcessId => _processId;
    public Project Project => _project ?? AutoAttachOpenProject() ?? throw new InvalidOperationException(
        "No project is attached. Call attach_project or open_project first.");

    /// <summary>
    /// Connecting to a portal (e.g. via list_tia_instances or after a server restart) does not select its project,
    /// which left tools failing with "No project is attached" while a project was open. If exactly one TIA Portal
    /// instance is running, or one is already connected, pick up the project it has open. Returns null otherwise.
    /// </summary>
    private Project? AutoAttachOpenProject()
    {
        lock (_sync)
        {
            if (_project != null) return _project;
            try
            {
                if (_portal == null)
                {
                    var running = TiaPortal.GetProcesses();
                    if (running.Count != 1) return null;
                    Connect(running[0].Attach(), running[0].Id);
                }
                foreach (Project p in _portal!.Projects)
                {
                    _project = p;
                    return _project;
                }
            }
            catch
            {
                // Fall through to the normal "No project is attached" message.
            }
            return null;
        }
    }

    /// <summary>
    /// Snapshot of every running TIA Portal instance of this Openness version.
    /// Never call Dispose() on the returned TiaPortalProcess objects: per the Openness manual (1.2.13)
    /// that closes the TIA Portal instance itself.
    /// </summary>
    public static IList<TiaPortalProcess> ListProcesses() => TiaPortal.GetProcesses();

    /// <summary>
    /// Returns the connected portal. With no connection, attaches to the first running instance,
    /// or starts a new one with UI if none is running.
    /// </summary>
    public TiaPortal EnsurePortal()
    {
        lock (_sync)
        {
            if (_portal != null)
                return _portal;

            var running = TiaPortal.GetProcesses();
            if (running.Count > 0)
                Connect(running[0].Attach(), running[0].Id);
            else
            {
                var portal = new TiaPortal(TiaPortalMode.WithUserInterface);
                Connect(portal, portal.GetCurrentProcess().Id);
            }
            return _portal!;
        }
    }

    /// <summary>
    /// Drops any current connection and attaches to a specific TIA Portal instance, chosen by process ID
    /// or by the path of the project it has open. With neither, attaches to the first running instance.
    /// Then attaches to the project open in that instance.
    /// </summary>
    public Project AttachToProcess(int? processId, string? projectPath)
    {
        lock (_sync)
        {
            var running = TiaPortal.GetProcesses();
            if (running.Count == 0)
                throw new InvalidOperationException("No TIA Portal instance is running.");

            TiaPortalProcess target;
            if (processId.HasValue)
            {
                target = running.FirstOrDefault(p => p.Id == processId.Value)
                         ?? throw new InvalidOperationException(
                             $"No TIA Portal instance with process ID {processId}. Running: {DescribeIds(running)}");
            }
            else if (!string.IsNullOrWhiteSpace(projectPath))
            {
                var wanted = Path.GetFullPath(projectPath);
                var matches = running.Where(p => p.ProjectPath != null &&
                    string.Equals(p.ProjectPath.FullName, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count == 0)
                    throw new InvalidOperationException(
                        $"No running TIA Portal instance has '{wanted}' open. Running: {DescribeIds(running)}");
                target = matches[0];
            }
            else
            {
                target = running[0];
            }

            // Already connected to this instance: just re-read its project.
            if (_portal != null && _processId == target.Id)
                return SelectOpenProject(_portal);

            DetachCore();
            Connect(target.Attach(), target.Id);
            return SelectOpenProject(_portal!);
        }
    }

    /// <summary>Attaches to the project open in the current (or first running) instance.</summary>
    public Project AttachOpenProject()
    {
        var portal = EnsurePortal();
        lock (_sync)
            return SelectOpenProject(portal);
    }

    public Project OpenProject(string path)
    {
        var portal = EnsurePortal();
        var fileInfo = new FileInfo(path);
        if (!fileInfo.Exists)
            throw new FileNotFoundException($"Project file not found: {path}");

        lock (_sync)
        {
            // Reuse a project that TIA Portal already has open (e.g. left over from a previous MCP session).
            foreach (Project p in portal.Projects)
            {
                if (string.Equals(p.Path.FullName, fileInfo.FullName, StringComparison.OrdinalIgnoreCase))
                {
                    _project = p;
                    return _project;
                }
            }

            _project = portal.Projects.Open(fileInfo);
            return _project;
        }
    }

    public void CloseProject()
    {
        lock (_sync)
        {
            _project?.Close();
            _project = null;
        }
    }

    /// <summary>
    /// Disconnects from TIA Portal without closing the project or the TIA Portal window.
    /// Returns the process ID that was detached, or null if nothing was connected.
    /// </summary>
    public int? Detach()
    {
        lock (_sync)
        {
            var id = _processId;
            DetachCore();
            return id;
        }
    }

    public void SaveProject()
    {
        Project.Save();
    }

    /// <summary>Openness' SaveAs takes a target folder: TIA keeps the project name and writes the project into it.</summary>
    public void SaveProjectAs(string directoryPath)
    {
        Project.SaveAs(new DirectoryInfo(directoryPath));
    }

    public void Dispose()
    {
        // Leave the project open in TIA; just drop the connection.
        Detach();
    }

    private void Connect(TiaPortal portal, int processId)
    {
        _portal = portal;
        _processId = processId;
        _project = null;
        portal.Disposed += OnPortalDisposed;
    }

    private Project SelectOpenProject(TiaPortal portal)
    {
        foreach (Project p in portal.Projects)
        {
            _project = p;
            return _project;
        }
        _project = null;
        throw new InvalidOperationException(
            $"TIA Portal instance (process {_processId}) has no project open. Use open_project to open one.");
    }

    private void DetachCore()
    {
        var portal = _portal;
        _portal = null;
        _project = null;
        _processId = null;
        if (portal == null)
            return;

        portal.Disposed -= OnPortalDisposed;
        try
        {
            // For an attached or UI-mode instance this severs the connection; TIA Portal keeps running.
            portal.Dispose();
        }
        catch
        {
            // The instance may already be gone (user closed TIA). Nothing left to release.
        }
    }

    /// <summary>TIA Portal was closed under us (or the connection was severed): forget it so the next call reconnects.</summary>
    private void OnPortalDisposed(object? sender, EventArgs e)
    {
        lock (_sync)
        {
            if (ReferenceEquals(sender, _portal) || sender == null)
            {
                _portal = null;
                _project = null;
                _processId = null;
            }
        }
    }

    private static string DescribeIds(IEnumerable<TiaPortalProcess> running) =>
        string.Join(", ", running.Select(p => $"{p.Id} ({p.ProjectPath?.FullName ?? "no project"})"));
}
