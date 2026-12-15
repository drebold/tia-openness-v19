using System.ComponentModel;
using ModelContextProtocol.Server;
using Siemens.Engineering;
using Siemens.Engineering.Compiler;
using Siemens.Engineering.HW;
using Siemens.Engineering.HW.Features;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.Types;
using static TiaOpennessMcp.Tools.PlcLookup;

namespace TiaOpennessMcp.Tools;

/// <summary>
/// Compile tools beyond a single block. All use ICompilable.Compile(), which compiles what changed; V19 Openness
/// has no rebuild-all option (CompilerOptions/BuildOptions were removed after V13 SP1).
/// </summary>
[McpServerToolType]
public static class CompileTools
{
    private static string Run(ICompilable? compilable, string what)
    {
        if (compilable == null)
            throw new InvalidOperationException($"{what} does not support compilation.");
        var result = compilable.Compile();
        var lines = new List<string> { $"{what}: {Summary(result)}" };
        BlockTools.AppendCompilerMessages(result.Messages, lines, "  ");
        return string.Join("\n", lines);
    }

    private static string Summary(CompilerResult r) => $"{r.State} ({r.ErrorCount} errors, {r.WarningCount} warnings)";

    [McpServerTool, Description(
        "Compiles the software of a PLC (all blocks, tags and types that changed) and returns the compiler state, counts " +
        "and every message with its path. Hardware is not included; use compile_hardware or compile_plc for that. " +
        "This is an incremental compile: V19 Openness has no 'rebuild all' option. The device must be offline.")]
    public static string CompileSoftware(TiaSession session, [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            return Run(plc.GetService<ICompilable>(), $"Software of '{plc.Name}'");
        }
        catch (Exception ex) { return ErrorText(ex); }
    }

    [McpServerTool, Description(
        "Compiles the hardware configuration of a device or of one device item (e.g. a CPU or rack). Give deviceName alone " +
        "to compile the whole device, hardware and software together (what compile_plc does); add itemName or itemPath to " +
        "compile hardware only for that item. itemPath is slash-separated from the head ('Rail/PLC_1'); itemName is searched " +
        "breadth-first. Returns the state, counts and messages. The device must be offline.")]
    public static string CompileHardware(TiaSession session,
        [Description("Device name")] string deviceName,
        [Description("Optional device item name; compiles only that item's hardware")] string? itemName = null,
        [Description("Optional slash-separated item path from the head")] string? itemPath = null,
        [Description("Optional slot number to pick between same-named items")] int? positionNumber = null)
    {
        try
        {
            var device = FindDevice(session.Project, deviceName);
            if (string.IsNullOrWhiteSpace(itemName) && string.IsNullOrWhiteSpace(itemPath))
                return Run(device.GetService<ICompilable>(), $"Device '{device.Name}' (hardware and software)");
            var item = FindItem(device, itemName, itemPath, positionNumber);
            return Run(item.GetService<ICompilable>(), $"Hardware of '{item.Name}' in '{device.Name}'");
        }
        catch (Exception ex) { return ErrorText(ex); }
    }

    [McpServerTool, Description(
        "Compiles one PLC device completely: hardware and software (for an F-CPU the software is compiled with F-activation " +
        "switched off). Returns the state, counts and every message. Incremental, not a rebuild all. The device must be offline.")]
    public static string CompilePlc(TiaSession session, [Description("Optional PLC device name; omit if there's only one PLC")] string? plcName = null)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            var device = AllDevices(session.Project).First(d => FindPlcOwner(d, plc));
            return Run(device.GetService<ICompilable>(), $"Device '{device.Name}' (hardware and software)");
        }
        catch (Exception ex) { return ErrorText(ex); }
    }

    private static bool FindPlcOwner(Device device, PlcSoftware plc)
    {
        foreach (DeviceItem item in device.DeviceItems)
            if (item.GetService<SoftwareContainer>()?.Software is PlcSoftware p && p.Name == plc.Name)
                return true;
        return false;
    }

    [McpServerTool, Description(
        "Compiles every block in a program block folder, including its subfolders, and returns the state, counts and " +
        "messages. folderPath is slash-separated from the block root ('Motors/Pumps'); an empty path compiles the root block " +
        "folder. Set types=true to compile a user-data-type folder (PLC data types) instead.")]
    public static string CompileFolder(TiaSession session,
        [Description("Slash-separated folder path; empty for the root folder")] string folderPath = "",
        [Description("Compile a PLC data type folder instead of a block folder")] bool types = false,
        [Description("Optional PLC device name")] string? plcName = null)
    {
        try
        {
            var plc = FindPlcSoftware(session.Project, plcName);
            var segments = (folderPath ?? "").Split('/').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
            ICompilable? compilable;
            if (types)
            {
                PlcTypeGroup group = plc.TypeGroup;
                foreach (var seg in segments)
                    group = (PlcTypeGroup?)group.Groups.Find(seg) ?? throw new InvalidOperationException($"Type folder '{seg}' not found in '{folderPath}'.");
                compilable = group.GetService<ICompilable>();
            }
            else
            {
                PlcBlockGroup group = plc.BlockGroup;
                foreach (var seg in segments)
                    group = group.Groups.Find(seg) ?? throw new InvalidOperationException($"Block folder '{seg}' not found in '{folderPath}'.");
                compilable = group.GetService<ICompilable>();
            }
            var label = $"{(types ? "Type" : "Block")} folder '{(segments.Length == 0 ? "(root)" : folderPath)}'";
            return Run(compilable, label);
        }
        catch (Exception ex) { return ErrorText(ex); }
    }

    [McpServerTool, Description(
        "Compiles every compilable device in the project (hardware and software), one after another, and returns one " +
        "summary line per device followed by its messages. Devices that cannot be compiled (e.g. plain IO devices) are " +
        "listed as skipped. Incremental, not a rebuild all. Devices must be offline.")]
    public static string CompileProject(TiaSession session)
    {
        try
        {
            var lines = new List<string>();
            foreach (var device in AllDevices(session.Project))
            {
                var compilable = device.GetService<ICompilable>();
                if (compilable == null) { lines.Add($"{device.Name}: skipped (not compilable)"); continue; }
                try { lines.Add(Run(compilable, device.Name)); }
                catch (Exception ex) { lines.Add($"{device.Name}: {ErrorText(ex)}"); }
            }
            return lines.Count == 0 ? "No devices in the project." : string.Join("\n", lines);
        }
        catch (Exception ex) { return ErrorText(ex); }
    }
}
