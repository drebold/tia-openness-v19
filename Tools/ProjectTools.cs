using System.ComponentModel;
using ModelContextProtocol.Server;

namespace TiaOpennessMcp.Tools;

[McpServerToolType]
public static class ProjectTools
{
    [McpServerTool, Description(
        "Opens a TIA Portal project from a .ap19 file path. Launches TIA Portal in visible UI mode " +
        "if it isn't already running. Must be called before any block operations.")]
    public static string OpenProject(TiaSession session, [Description("Full path to the .ap19 project file")] string path)
    {
        try
        {
            var project = session.OpenProject(path);
            return $"Opened project '{project.Name}' from {path}";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Lists the running TIA Portal instances: process ID, open project path, UI mode and how many other " +
        "Openness sessions are attached. Use it to pick an instance for attach_project. Marks the one this server is connected to.")]
    public static string ListTiaInstances(TiaSession session)
    {
        try
        {
            // Never Dispose() a TiaPortalProcess: per the Openness manual (1.2.13) it closes that TIA Portal instance.
            var running = TiaSession.ListProcesses();
            if (running.Count == 0)
                return "No TIA Portal instances are running.";
            var lines = running.Select(p =>
                $"{(p.Id == session.ProcessId ? "* " : "  ")}ProcessId: {p.Id} | Project: {p.ProjectPath?.FullName ?? "(none)"} " +
                $"| Mode: {p.Mode} | OtherSessions: {p.AttachedSessions.Count}");
            return string.Join("\n", lines) +
                   (session.ProcessId.HasValue ? "\n(* = connected)" : "\n(not connected to any instance)");
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Attaches to the project open in a running TIA Portal instance, without needing to open it. " +
        "Pick the instance by processId or by the project path it has open (see list_tia_instances); with neither, " +
        "uses the current connection or the first running instance. Switching instances drops the old connection first.")]
    public static string AttachProject(
        TiaSession session,
        [Description("Process ID of the TIA Portal instance, from list_tia_instances. Optional.")] int? processId = null,
        [Description("Full path of the .ap* project open in the instance to attach to. Optional.")] string? projectPath = null)
    {
        try
        {
            var project = processId.HasValue || !string.IsNullOrWhiteSpace(projectPath)
                ? session.AttachToProcess(processId, projectPath)
                : session.AttachOpenProject();
            return $"Attached to open project '{project.Name}' at {project.Path} (TIA process {session.ProcessId})";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description("Saves the currently open TIA Portal project.")]
    public static string SaveProject(TiaSession session)
    {
        try
        {
            session.SaveProject();
            return "Project saved.";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Saves the currently open project into another folder (Openness SaveAs). The argument is a folder, not a file name: " +
        "TIA keeps the project's name and writes it into that folder. Returns the project's path afterwards.")]
    public static string SaveProjectAs(
        TiaSession session,
        [Description("Target folder, e.g. 'C:\\Projects\\Backup'. Created by TIA if it does not exist.")] string directoryPath)
    {
        try
        {
            session.SaveProjectAs(directoryPath);
            return $"Project saved as {session.Project.Path.FullName}";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Reads the state of the project this server is connected to: name, file path, whether it has unsaved changes, " +
        "the project's own Version field (free text from project properties, often empty) and last-modified time. " +
        "Call it to confirm which project is open before changing anything.")]
    public static string ProjectInfo(TiaSession session)
    {
        try
        {
            var project = session.Project;
            return $"Name: {project.Name}\n" +
                   $"Path: {project.Path.FullName}\n" +
                   $"IsModified: {project.IsModified}\n" +
                   $"ProjectVersion: {(string.IsNullOrEmpty(project.Version) ? "(not set)" : project.Version)}\n" +
                   $"LastModified: {project.LastModified:u}";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Disconnects this server from TIA Portal without closing the project or TIA Portal. Use it to reset a stuck " +
        "connection or before attaching to another instance. The next tool call reconnects.")]
    public static string DetachProject(TiaSession session)
    {
        try
        {
            var id = session.Detach();
            return id.HasValue ? $"Detached from TIA Portal process {id}." : "Not connected; nothing to detach.";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description("Closes the currently open project in TIA Portal (the project is closed in the UI too). Use detach_project to only disconnect.")]
    public static string CloseProject(TiaSession session)
    {
        try
        {
            session.CloseProject();
            return "Project closed.";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }
}
