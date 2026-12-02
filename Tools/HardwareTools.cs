using System.ComponentModel;
using System.Linq;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using Siemens.Engineering;
using Siemens.Engineering.HW;
using static TiaOpennessMcp.Tools.PlcLookup;

namespace TiaOpennessMcp.Tools;

[McpServerToolType]
public static class HardwareTools
{
    [McpServerTool, Description(
        "Searches the TIA Portal hardware catalog for entries matching a filter string (e.g. an order number like " +
        "'6ES7 511-1FL03-0AB0'). Returns TypeName, ArticleNumber, and the exact TypeIdentifier string needed by " +
        "add_hardware/add_module. Use this before those tools whenever the type identifier isn't already known — " +
        "guessing the version suffix (the '/Vx.y' part) almost always fails.")]
    public static string FindHardwareCatalog(
        TiaSession session,
        [Description("Filter string, e.g. an order number like '6ES7 511-1FL03-0AB0'")] string filter)
    {
        try
        {
            var portal = session.EnsurePortal();
            var entries = portal.HardwareCatalog.Find(filter);
            if (entries.Count == 0)
                return "No matching catalog entries found.";

            return string.Join("\n", entries.Select(e => $"{e.TypeName}\t{e.ArticleNumber}\t{e.TypeIdentifier}"));
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Adds a new hardware device (e.g. a CPU, CM/CP module, or other catalog item) to the project's device list. " +
        "Requires the exact catalog type identifier, e.g. 'OrderNumber:6ES7 510-1DJ01-0AB0/V2.0' for an S7-1500 CPU 1510-1 PN. " +
        "Find type identifiers by reading the TypeIdentifier of an existing device/module in this project (e.g. via export), " +
        "or from the TIA Portal hardware catalog / Siemens documentation.")]
    public static string AddHardware(
        TiaSession session,
        [Description("Catalog type identifier of the hardware to add, e.g. 'OrderNumber:6ES7 510-1DJ01-0AB0/V2.0'")] string typeIdentifier,
        [Description("Name for the new device (station) as shown in the project tree, e.g. 'PLC_2'")] string deviceName,
        [Description("Name for the device's first item/module. Defaults to deviceName if omitted.")] string? deviceItemName = null)
    {
        try
        {
            // Idempotent: a retry after a timed-out call must not create a second station.
            var existing = AllDevices(session.Project).FirstOrDefault(d => d.Name.Equals(deviceName, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                var existingHead = HeadItemOf(existing);
                return $"OK: device '{existing.Name}' already exists (head item '{existingHead?.Name}', {existingHead?.TypeIdentifier}); nothing created.";
            }

            var itemName = deviceItemName ?? deviceName;
            var device = session.Project.Devices.CreateWithItem(typeIdentifier, deviceName, itemName);

            // Set both names explicitly: the device must be named deviceName and its head item itemName,
            // whatever order the Openness overload takes them in.
            // Head first, station name last (see RenameDevice: renaming a COM800 head renames the station).
            var head = HeadItemOf(device);
            if (head != null && head.Name != itemName)
                head.Name = itemName;
            if (device.Name != deviceName)
                device.Name = deviceName;

            return $"OK: added device '{device.Name}' with head item '{head?.Name}' ({typeIdentifier}).";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Lists the device tree (device items, slots, and type identifiers) of a device in the project, or all devices " +
        "if deviceName is omitted — including devices organized into project-tree folders, shown as 'FolderPath/DeviceName'. " +
        "Use this before add_module to see existing slot layout/numbering and to check " +
        "whether a rack already has structure (e.g. a BusAdapter) auto-created by add_hardware.")]
    public static string ListHardware(
        TiaSession session,
        [Description("Optional device name to inspect; omit to list all devices in the project")] string? deviceName = null)
    {
        try
        {
            var lines = new List<string>();

            if (deviceName == null)
            {
                CollectDevices(session.Project.Devices, "", lines);
                CollectDevices(session.Project.UngroupedDevicesGroup.Devices, "", lines);
                foreach (DeviceUserGroup group in session.Project.DeviceGroups)
                    CollectDevicesInGroup(group, "", lines);
            }
            else
            {
                var device = FindDevice(session.Project, deviceName);
                lines.Add($"Device: {device.Name}");
                foreach (DeviceItem item in device.Items)
                    CollectDeviceItems(item, "  ", lines);
            }

            return lines.Count == 0 ? "No devices found." : string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    private static void CollectDevices(DeviceComposition devices, string groupPath, List<string> lines)
    {
        foreach (Device device in devices)
        {
            lines.Add($"Device: {groupPath}{device.Name}");
            foreach (DeviceItem item in device.Items)
                CollectDeviceItems(item, "  ", lines);
        }
    }

    private static void CollectDevicesInGroup(DeviceUserGroup group, string groupPath, List<string> lines)
    {
        var path = $"{groupPath}{group.Name}/";
        CollectDevices(group.Devices, path, lines);
        foreach (DeviceUserGroup sub in group.Groups)
            CollectDevicesInGroup(sub, path, lines);
    }

    private static void CollectDeviceItems(DeviceItem item, string indent, List<string> lines)
    {
        var addresses = string.Join(", ", item.Addresses.Select(a => $"{a.IoType}@{a.StartAddress}len{a.Length}"));
        lines.Add($"{indent}[{item.PositionNumber}] {item.Name}\t{item.TypeIdentifier}\tplugged={item.IsPlugged}" +
                   (addresses.Length > 0 ? $"\taddr=[{addresses}]" : ""));
        foreach (DeviceItem sub in item.Items)
            CollectDeviceItems(sub, indent + "  ", lines);
    }

    private static DeviceItem FindRailContainer(Device device, string? containerName)
    {
        if (containerName is not null && !string.IsNullOrWhiteSpace(containerName))
        {
            return FindDeviceItem(device, containerName)
                ?? throw new InvalidOperationException(
                    $"No container named '{containerName}' found on device '{device.Name}'. " +
                    $"Top-level items: {string.Join(", ", device.Items.Select(i => i.Name))}.");
        }

        foreach (DeviceItem item in device.Items)
        {
            if (item.Name.StartsWith("Rack_", StringComparison.OrdinalIgnoreCase) ||
                item.Name.StartsWith("Rail_", StringComparison.OrdinalIgnoreCase) ||
                item.Name.Equals("Rack", StringComparison.OrdinalIgnoreCase) ||
                item.Name.Equals("Rail", StringComparison.OrdinalIgnoreCase))
                return item;
        }
        throw new InvalidOperationException(
            $"No rail/rack container (e.g. 'Rack_0', 'Rail_0' or 'Rail') found on device '{device.Name}'. " +
            $"Top-level items: {string.Join(", ", device.Items.Select(i => i.Name))}. " +
            "Pass containerName to choose the container explicitly.");
    }

    [McpServerTool, Description(
        "Plugs a new module (e.g. digital/analog I/O, CM, CP) into an existing device's rack at a specific slot. " +
        "Requires the exact catalog type identifier, e.g. 'OrderNumber:6ES7 521-1BH50-0AA0' for a DI16x24VDC module. " +
        "Modules are plugged into the device's rail/rack container item (e.g. 'Rack_0' for ET200SP, 'Rail_0' for S7-1500, " +
        "'Rail' for COM800), not the device itself — use list_hardware first to see the container name and existing slot numbers. " +
        "If the container name is not one of the defaults, pass it as containerName. " +
        "positionNumber is the physical slot: the head module (CPU/IM) typically occupies slot 0 or 1, so additional " +
        "modules usually start at the next free slot. Check the existing layout before picking a slot.")]
    public static string AddModule(
        TiaSession session,
        [Description("Name of the existing device (station) to plug the module into, e.g. 'PLC_1'")] string deviceName,
        [Description("Catalog type identifier of the module to add, e.g. 'OrderNumber:6ES7 521-1BH50-0AA0'")] string typeIdentifier,
        [Description("Name for the new module, e.g. 'DI16'")] string moduleName,
        [Description("Rack slot/position number where the module should be plugged")] int positionNumber,
        [Description("Optional name of the rail/rack container item to plug into, e.g. 'Rail' for COM800, or 'Rack_1' or a breaker such as 'ak1.3-40F2' for a nested container. Defaults to the first Rack_*/Rail_*/Rack/Rail item.")] string? containerName = null,
        [Description("Optional firmware/version, written with the V prefix, e.g. 'V4.1' (a bare number such as 4.1 is rejected by the MCP client). Replaces the /Vx.y suffix of typeIdentifier and aligns the device head and any COM060 on the device to the same version (ChangeType), so they stay consistent.")] string? version = null)
    {
        try
        {
            var device = FindDevice(session.Project, deviceName);
            var rail = FindRailContainer(device, containerName);
            var plugType = version == null ? typeIdentifier : WithVersion(typeIdentifier, version);
            var module = rail.PlugNew(plugType, moduleName, positionNumber);

            var lines = new List<string>
            {
                $"OK: added module '{module.Name}' ({plugType}) at slot {positionNumber} in '{rail.Name}' on device '{deviceName}'."
            };
            if (version != null)
                lines.AddRange(AlignVersions(device, version));
            lines.Add("Versions now: " + string.Join("; ", VersionReport(device)));
            return string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Read-only: lists a device item's attributes (names and current values) and its child items. Use it to find " +
        "attribute names for settings that have no dedicated tool, such as the COM800 breaker measurement data. " +
        "Select the item by itemName (the head item, which is the shallowest match, wins over same-named children), " +
        "by itemPath (slash-separated from the head, e.g. 'ak1.1-k723/ak1.1-k723'), and/or by positionNumber (slot). " +
        "Use itemPath or positionNumber when several items share the name.")]
    public static string DeviceItemInfo(
        TiaSession session,
        [Description("Name of the device (station), e.g. 'ak1.3-601U2'")] string deviceName,
        [Description("Name of the device item to inspect, e.g. 'ak1.3-601U2' or 'PROFINET'. Optional if itemPath is given.")] string? itemName = null,
        [Description("Slash-separated path of item names from the head down, e.g. 'Rail/ak1.1-k723/ak1.1-k723'. Optional.")] string? itemPath = null,
        [Description("Slot/position number of the item within its container. Optional; disambiguates same-named items.")] int? positionNumber = null)
    {
        try
        {
            var device = FindDevice(session.Project, deviceName);
            var item = FindItem(device, itemName, itemPath, positionNumber);

            var lines = new List<string> { $"Item: {item.Name}\t{item.TypeIdentifier}" };
            foreach (var info in item.GetAttributeInfos())
            {
                string value;
                try { value = Convert.ToString(item.GetAttribute(info.Name)) ?? "<null>"; }
                catch (Exception ex) { value = $"<{ex.GetType().Name}>"; }
                lines.Add($"  {info.Name} = {value}");
            }
            foreach (DeviceItem sub in item.Items)
                lines.Add($"  child: [{sub.PositionNumber}] {sub.Name}\t{sub.TypeIdentifier}");
            return string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Changes the hardware type of a device item, like 'Change device' in the TIA hardware view: swap a CPU, " +
        "head module or module for another article number, or only change its firmware version. Give the new " +
        "typeIdentifier (from find_hardware_catalog, e.g. 'OrderNumber:6ES7 511-1AK02-0AB0/V3.1'), or only version " +
        "(e.g. 'V3.1') to keep the article number and replace the /Vx.y suffix. Without itemName/itemPath it changes " +
        "the device's head item (CPU or IM). Openness has no pre-check, so an incompatible type is reported as an error " +
        "and nothing changes. TIA may drop settings that don't fit the new type: run device_item_info and " +
        "list_io_systems afterwards to check addresses and the IO-system assignment.")]
    public static string ChangeDeviceType(
        TiaSession session,
        [Description("Name of the device (station), e.g. 'PLC_1'")] string deviceName,
        [Description("New catalog type identifier, e.g. 'OrderNumber:6ES7 511-1AK02-0AB0/V3.1'. Optional if version is given.")] string? typeIdentifier = null,
        [Description("New firmware version with the V prefix, e.g. 'V3.1'. Alone it keeps the current article number; with typeIdentifier it replaces that one's /Vx.y suffix.")] string? version = null,
        [Description("Name of the item to change. Omit to change the head item (CPU/IM).")] string? itemName = null,
        [Description("Slash-separated path of item names from the head down, e.g. 'Rail/ak1.1-k723'. Optional.")] string? itemPath = null,
        [Description("Slot/position number of the item. Optional; disambiguates same-named items.")] int? positionNumber = null,
        [Description("With version: also bring the head and any COM060 on the device to the same version, as add_module does. Default false.")] bool alignDevice = false)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(typeIdentifier) && string.IsNullOrWhiteSpace(version))
                return "ERROR: give typeIdentifier, version, or both.";

            var device = FindDevice(session.Project, deviceName);
            var byName = !string.IsNullOrWhiteSpace(itemName) || !string.IsNullOrWhiteSpace(itemPath);
            var item = byName
                ? FindItem(device, itemName, itemPath, positionNumber)
                : HeadItemOf(device) ?? throw new InvalidOperationException($"Device '{deviceName}' has no head item; pass itemName.");

            var before = item.TypeIdentifier;
            var target = string.IsNullOrWhiteSpace(typeIdentifier) ? before : typeIdentifier!.Trim();
            if (!string.IsNullOrWhiteSpace(version))
                target = WithVersion(target, version!);

            var lines = new List<string>();
            if (string.Equals(before, target, StringComparison.OrdinalIgnoreCase))
            {
                lines.Add($"OK: '{item.Name}' is already {before}; nothing changed.");
            }
            else
            {
                var name = item.Name;
                item.ChangeType(target);
                // ChangeType may replace the underlying object, so look the item up again before reading it.
                string after;
                try { after = item.TypeIdentifier; }
                catch
                {
                    var again = byName ? FindItem(device, itemName, itemPath, positionNumber) : HeadItemOf(device);
                    after = again?.TypeIdentifier ?? "<item not found after change>";
                }
                lines.Add($"OK: changed '{name}' on '{deviceName}' from {before} to {after}.");
            }

            if (alignDevice && !string.IsNullOrWhiteSpace(version))
            {
                lines.AddRange(AlignVersions(device, version!));
                lines.Add("Versions now: " + string.Join("; ", VersionReport(device)));
            }
            lines.Add("Check settings with device_item_info and the IO-system assignment with list_io_systems.");
            return string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "") +
                   " Nothing was changed if the error came from ChangeType.";
        }
    }

    [McpServerTool, Description(
        "Writes an attribute of a device item, e.g. a breaker's measurement setting once its attribute name is known " +
        "from device_item_info. The value is parsed to the attribute's current type (enums by name). " +
        "Returns the value before and after.")]
    public static string SetDeviceItemAttribute(
        TiaSession session,
        [Description("Name of the device (station), e.g. 'ak1.3-601U2'")] string deviceName,
        [Description("Name of the device item, e.g. 'ak1.3-601U2' or 'PROFINET'")] string itemName,
        [Description("Attribute name as listed by device_item_info")] string attributeName,
        [Description("New value, e.g. 'IoDevice' for an enum or '100' for a number")] string value)
    {
        try
        {
            var device = FindDevice(session.Project, deviceName);
            var item = FindDeviceItem(device, itemName)
                ?? throw new InvalidOperationException($"No device item named '{itemName}' found on device '{deviceName}'.");

            var before = item.GetAttribute(attributeName);
            var typed = before is Enum
                ? Enum.Parse(before.GetType(), value, ignoreCase: true)
                : Convert.ChangeType(value, before?.GetType() ?? typeof(string));
            item.SetAttribute(attributeName, typed);
            return $"OK: {deviceName} / {itemName} / {attributeName} was {before}, now {item.GetAttribute(attributeName)}.";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Deletes device items that match a name and slot number, e.g. a breaker 'ak1.3-40F6' at slot 3 or stray " +
        "'Basic type 5' entries. Without containerName it searches the whole device recursively — every nesting level, " +
        "including breakers inside the 'Rail' and their sub-items — plus unplugged items. With containerName it searches " +
        "only the items below that container (its whole subtree). Deletion only proceeds when the number of matches equals " +
        "expectedCount, so nothing is removed by accident. This cannot be undone.")]
    public static string DeleteDeviceItems(
        TiaSession session,
        [Description("Name of the device (station), e.g. 'ak1.3-601U2'")] string deviceName,
        [Description("Name of the device item to delete, e.g. 'ak1.3-40F6' or 'Basic type 5'")] string itemName,
        [Description("Slot/position number of the items to delete, e.g. 3")] int positionNumber,
        [Description("Number of items expected to match; deletion only proceeds if the count matches")] int expectedCount,
        [Description("Optional container to search below, e.g. 'Rail' for breakers. Omit to search the whole device.")] string? containerName = null)
    {
        try
        {
            var device = FindDevice(session.Project, deviceName);
            var scope = ScopeOf(device, containerName);
            var matches = scope
                .Where(i => i.Name.Equals(itemName, StringComparison.OrdinalIgnoreCase) && i.PositionNumber == positionNumber)
                .ToList();

            if (matches.Count != expectedCount)
                return $"ERROR: found {matches.Count} matching item(s), expected {expectedCount}. Nothing deleted.";

            foreach (var item in matches)
                item.Delete();
            return $"OK: deleted {matches.Count} '{itemName}' item(s) at slot {positionNumber} on '{deviceName}'.";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Moves one device item (matched by name and slot) under a container item with PlugMove, e.g. a stray " +
        "device-level 'Basic type 5' into breaker 'ak1.3-20F1' at position 3. Searches the whole device unless " +
        "sourceContainerName is given. Moves only the first match.")]
    public static string MoveDeviceItem(
        TiaSession session,
        [Description("Name of the device (station), e.g. 'ak1.3-601U2'")] string deviceName,
        [Description("Name of the device item to move, e.g. 'Basic type 5'")] string itemName,
        [Description("Slot/position number of the item to move, e.g. 3")] int sourcePositionNumber,
        [Description("Name of the container item to move it under, e.g. 'ak1.3-20F1'")] string containerName,
        [Description("Position number inside the container, e.g. 3")] int positionNumber,
        [Description("Optional container to search for the source item in, e.g. 'Rail'. Omit to search the whole device.")] string? sourceContainerName = null)
    {
        try
        {
            var device = FindDevice(session.Project, deviceName);
            var source = ScopeOf(device, sourceContainerName)
                .FirstOrDefault(i => i.Name.Equals(itemName, StringComparison.OrdinalIgnoreCase) && i.PositionNumber == sourcePositionNumber)
                ?? throw new InvalidOperationException($"No '{itemName}' at slot {sourcePositionNumber} on '{deviceName}'.");
            var container = FindDeviceItem(device, containerName)
                ?? throw new InvalidOperationException($"No device item named '{containerName}' found on device '{deviceName}'.");

            var moved = container.PlugMove(source, positionNumber);
            return $"OK: moved '{itemName}' from device level into '{containerName}' at position {positionNumber}; now {moved.Name} (parent {(moved.Parent as DeviceItem)?.Name ?? "device"}).";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Read-only check before plugging: lists the valid container types for a module type (ModuleInformationProvider) " +
        "and asks TIA whether the module can be plugged into the named container at the position (CanPlugNew). Changes nothing.")]
    public static string CheckPlug(
        TiaSession session,
        [Description("Name of the device (station), e.g. 'ak1.3-601U2'")] string deviceName,
        [Description("Name of the container device item, e.g. 'ak1.3-40F2'")] string containerName,
        [Description("Type identifier of the module, e.g. 'System:Device.3VACOMMeasurement'")] string typeIdentifier,
        [Description("Position number to test, e.g. 3")] int positionNumber,
        [Description("Name to use for the test, e.g. 'Basic type 5'")] string moduleName)
    {
        try
        {
            var device = FindDevice(session.Project, deviceName);
            var container = FindDeviceItem(device, containerName)
                ?? throw new InvalidOperationException($"No device item named '{containerName}' found on device '{deviceName}'.");

            var provider = session.Project.HwUtilities.Find("ModuleInformationProvider")
                as Siemens.Engineering.HW.Utilities.ModuleInformationProvider;
            var containerTypes = provider == null
                ? "(ModuleInformationProvider not available)"
                : string.Join(", ", provider.FindContainerTypes(typeIdentifier));

            var canPlug = container.CanPlugNew(typeIdentifier, moduleName, positionNumber);
            return $"Container '{containerName}' ({container.TypeIdentifier}); valid container types for {typeIdentifier}: [{containerTypes}]; CanPlugNew at {positionNumber} = {canPlug}.";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Deletes a whole device (station) from the project, e.g. a COM800 with its rail, head, PROFINET interface and " +
        "breakers. This cannot be undone; re-create the station with add_hardware afterwards.")]
    public static string DeleteDevice(
        TiaSession session,
        [Description("Name of the device (station) to delete, e.g. 'ak1.3-601U2'")] string deviceName)
    {
        try
        {
            var device = FindDevice(session.Project, deviceName);
            device.Delete();
            return $"OK: deleted device '{deviceName}'.";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Renames a device (station) in the project tree, e.g. 'ET 200SP station_8' to 'K451'. It sets the station's own " +
        "name, which works for every device type. Optionally also renames its head item (the first device item, e.g. the " +
        "IM or COM800 head) with newHeadItemName.")]
    public static string RenameDevice(
        TiaSession session,
        [Description("Current name of the device (station), e.g. 'ET 200SP station_8'")] string deviceName,
        [Description("New name for the device (station), e.g. 'K451'")] string newName,
        [Description("Optional new name for the head item (first device item). Omit to leave it unchanged.")] string? newHeadItemName = null)
    {
        try
        {
            var device = FindDevice(session.Project, deviceName);

            // Head first, station name last: on a COM800 renaming the head item also renames the station in TIA,
            // so setting the station name afterwards keeps newName.
            var note = "";
            var head = HeadItemOf(device);
            if (!string.IsNullOrWhiteSpace(newHeadItemName) && head != null)
            {
                var oldHeadName = head.Name;
                head.Name = newHeadItemName;
                note = $", head item '{oldHeadName}' -> '{newHeadItemName}'";
            }
            if (device.Name != newName)
                device.Name = newName;
            return $"OK: device '{deviceName}' renamed to '{device.Name}'{note}.";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Creates a folder in the project tree (Devices & networks), e.g. 'ak1.3' for COM800 stations. A nested path such " +
        "as 'Cabinets/ak1.3' is created level by level, and folders that already exist are reused. Put devices in it with " +
        "move_device_to_folder.")]
    public static string CreateFolder(
        TiaSession session,
        [Description("Folder path from the project tree root, e.g. 'ak1.3' or 'Cabinets/ak1.3'")] string folderPath)
    {
        try
        {
            var existed = FindFolder(session.Project, folderPath, create: false) != null;
            FindFolder(session.Project, folderPath, create: true);
            return existed ? $"OK: folder '{folderPath}' already exists." : $"OK: created folder '{folderPath}'.";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Moves a device (station) into a project-tree folder, creating the folder if needed, e.g. a COM800 into 'ak1.3'. " +
        "Openness has no direct move for devices, so this renames the original temporarily, copies it into the folder " +
        "through the project library, compares the item counts, and only then deletes the original and gives the copy " +
        "the original name. If the counts differ, the copy is removed and the original is restored. The copy keeps the " +
        "device's settings, but for an IO device run list_io_systems afterwards to verify its IO-system assignment.")]
    public static string MoveDeviceToFolder(
        TiaSession session,
        [Description("Name of the device (station) to move, e.g. 'ak1.3-601U2'")] string deviceName,
        [Description("Target folder path from the project tree root, e.g. 'ak1.3'")] string folderPath)
    {
        try
        {
            var project = session.Project;
            var source = FindDevice(project, deviceName);
            var folder = FindFolder(project, folderPath, create: true)!;
            if (folder.Devices.Find(deviceName) != null)
                return $"OK: '{deviceName}' is already in folder '{folderPath}'.";

            var sourceItemCount = CountItems(source);
            var sourceHeadName = HeadItemOf(source)?.Name;
            var temporaryName = deviceName + "_moving";
            source.Name = temporaryName;

            var copy = CopyDevice(project, source, folder.Devices);
            var copyItemCount = CountItems(copy);
            if (copyItemCount != sourceItemCount)
            {
                copy.Delete();
                source.Name = deviceName;
                return $"ERROR: the copy has {copyItemCount} items but the original has {sourceItemCount}. " +
                       $"The copy was removed and '{deviceName}' is unchanged. Nothing moved.";
            }

            source.Delete();
            // TIA suffixes the pasted head item ('X_1') because the original still existed. Restore its name now.
            var copyHead = HeadItemOf(copy);
            if (sourceHeadName != null && copyHead != null && copyHead.Name != sourceHeadName)
                copyHead.Name = sourceHeadName;
            copy.Name = deviceName;
            return $"OK: moved '{deviceName}' into folder '{folderPath}' ({copyItemCount} items).";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    [McpServerTool, Description(
        "Copies an existing device (station) to a new device with its head, modules, breakers, COM060 and interface " +
        "settings, using the project library's copy mechanism (the same as copy/paste in the project tree). A COM800 copied " +
        "this way keeps the IO connectors that add_hardware + add_module cannot recreate. The copy goes into folderPath " +
        "(created if needed) or the project root if folderPath is omitted.")]
    public static string CopyDevice(
        TiaSession session,
        [Description("Name of the device (station) to copy, e.g. 'ak1.3-601U2'")] string sourceDeviceName,
        [Description("Name for the new device, e.g. 'ak1.3-602U2'")] string newName,
        [Description("Optional target folder path, e.g. 'ak1.3'. Omit to put the copy at the project root.")] string? folderPath = null,
        [Description("Optional new name for the copy's head item. Omit to name it like the new device (when the source's head item is named like its device) or keep the name TIA gave it.")] string? newHeadItemName = null)
    {
        try
        {
            var project = session.Project;
            if (AllDevices(project).Any(d => d.Name.Equals(newName, StringComparison.OrdinalIgnoreCase)))
                return $"ERROR: a device named '{newName}' already exists. Nothing copied.";

            var source = FindDevice(project, sourceDeviceName);
            var target = folderPath == null ? project.Devices : FindFolder(project, folderPath, create: true)!.Devices;
            var copy = CopyDevice(project, source, target);
            // Head first, station name last (see RenameDevice).
            var head = HeadItemOf(copy);
            // TIA suffixes the pasted head item ('X_1') because the source's head still has that name. If the source
            // follows the usual convention (head item named like its station), name the copy's head like the copy.
            var sourceHeadName = HeadItemOf(source)?.Name;
            if (string.IsNullOrWhiteSpace(newHeadItemName) && sourceHeadName == source.Name)
                newHeadItemName = newName;
            if (!string.IsNullOrWhiteSpace(newHeadItemName) && head != null && head.Name != newHeadItemName)
                head.Name = newHeadItemName;
            if (copy.Name != newName)
                copy.Name = newName;

            return $"OK: copied '{sourceDeviceName}' to '{copy.Name}'" +
                   (folderPath != null ? $" in folder '{folderPath}'" : "") +
                   $" ({CountItems(copy)} items, source {CountItems(source)}).";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    /// <summary>
    /// Copies a device into a device composition through a temporary project-library master copy, the same mechanism
    /// as copy/paste in the project tree. The temporary master copy is deleted afterwards.
    /// </summary>
    private static Device CopyDevice(Project project, Device source, DeviceComposition target)
    {
        var master = project.ProjectLibrary.MasterCopyFolder.MasterCopies.Create(source);
        try
        {
            return target.CreateFrom(master);
        }
        finally
        {
            master.Delete();
        }
    }

    /// <summary>Walks 'A/B/C' down the project tree's device folders. Creates missing levels when create is true.</summary>
    private static DeviceUserGroup? FindFolder(Project project, string folderPath, bool create)
    {
        var segments = folderPath.Split('/').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
        if (segments.Length == 0)
            throw new InvalidOperationException("folderPath is empty.");

        DeviceUserGroup? group = null;
        DeviceUserGroupComposition level = project.DeviceGroups;
        foreach (var segment in segments)
        {
            group = level.Find(segment) ?? (create ? level.Create(segment) : null);
            if (group == null)
                return null;
            level = group.Groups;
        }
        return group;
    }

    private static int CountItems(Device device) => AllItems(device.Items).Count() + device.UnpluggedItems.Count();

    private static readonly Regex VersionSuffix = new(@"/V\d+(\.\d+)*$", RegexOptions.IgnoreCase);

    /// <summary>Accepts '4.1' or 'V4.1' and returns '4.1'.</summary>
    private static string NormalizeVersion(string version)
    {
        var v = version.Trim();
        return v.StartsWith("V", StringComparison.OrdinalIgnoreCase) ? v[1..] : v;
    }

    /// <summary>Replaces (or appends) the '/Vx.y' suffix of a type identifier.</summary>
    private static string WithVersion(string typeIdentifier, string version) =>
        VersionSuffix.Replace(typeIdentifier, "") + "/V" + NormalizeVersion(version);

    /// <summary>The '/Vx.y' version of a type identifier, or null. Sub-items such as PROFINET ports have no type identifier.</summary>
    private static string? VersionOf(string? typeIdentifier)
    {
        if (string.IsNullOrEmpty(typeIdentifier))
            return null;
        var match = VersionSuffix.Match(typeIdentifier);
        return match.Success ? match.Value.Substring(2) : null;
    }

    /// <summary>The head item and any COM060 on the device: the parts that must match the breaker's version.</summary>
    private static List<DeviceItem> VersionedItems(Device device)
    {
        var head = HeadItemOf(device);
        var result = new List<DeviceItem>();
        if (head != null)
            result.Add(head);
        result.AddRange(AllItems(device.Items).Where(i =>
            !ReferenceEquals(i, head) &&
            (i.Name.IndexOf("COM060", StringComparison.OrdinalIgnoreCase) >= 0 ||
             (i.TypeIdentifier ?? "").IndexOf("COM060", StringComparison.OrdinalIgnoreCase) >= 0)));
        return result;
    }

    /// <summary>Changes the head and COM060 items whose version differs from the requested one (ChangeType). Returns one line each.</summary>
    private static List<string> AlignVersions(Device device, string version)
    {
        var wanted = NormalizeVersion(version);
        var lines = new List<string>();
        foreach (var item in VersionedItems(device))
        {
            var current = VersionOf(item.TypeIdentifier);
            if (current == null || current == wanted)
                continue;
            try
            {
                item.ChangeType(WithVersion(item.TypeIdentifier, wanted));
                lines.Add($"Aligned '{item.Name}' from V{current} to V{wanted}.");
            }
            catch (Exception ex)
            {
                lines.Add($"WARNING: could not align '{item.Name}' from V{current} to V{wanted}: {ex.Message}");
            }
        }
        return lines;
    }

    private static List<string> VersionReport(Device device) =>
        VersionedItems(device).Select(i => $"{i.Name} V{VersionOf(i.TypeIdentifier) ?? "?"}").ToList();

    /// <summary>Items to search: the whole device (every item plus unplugged ones) or only the children of one container.</summary>
    private static IEnumerable<DeviceItem> ScopeOf(Device device, string? containerName)
    {
        if (containerName == null)
            return AllItems(device.Items).Concat(device.UnpluggedItems);

        var container = FindDeviceItem(device, containerName)
            ?? throw new InvalidOperationException($"No device item named '{containerName}' found on device '{device.Name}'.");
        return AllItems(container.Items);
    }

    private static IEnumerable<DeviceItem> AllItems(IEnumerable<DeviceItem> items)
    {
        foreach (var item in items)
        {
            yield return item;
            foreach (var sub in AllItems(item.Items))
                yield return sub;
        }
    }

    private static DeviceItem? FindDeviceItem(Device device, string name)
    {
        foreach (DeviceItem item in device.Items)
        {
            var found = FindDeviceItemRecursive(item, name);
            if (found != null) return found;
        }
        return null;
    }

    private static DeviceItem? FindDeviceItemRecursive(DeviceItem item, string name)
    {
        if (item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return item;
        foreach (DeviceItem sub in item.Items)
        {
            var found = FindDeviceItemRecursive(sub, name);
            if (found != null) return found;
        }
        return null;
    }

    [McpServerTool, Description(
        "Sets the start byte address of a module's I/O address range (e.g. so a DI module starts at IB0 instead of " +
        "whatever TIA auto-assigned). ioType must be 'Input' or 'Output' — analog and digital modules both use these " +
        "(an AI module's 'Input' address is still a byte offset; IW100 means StartAddress=100). Select the item by " +
        "moduleName (the shallowest match wins; same-named items at one level are an error), by itemPath " +
        "(slash-separated from the head, e.g. 'Rail/ak1.3-41F6/Control bytes'), or by parentName plus moduleName " +
        "(e.g. parentName 'ak1.3-41F6', moduleName 'Control bytes'). positionNumber picks between same-named items. " +
        "If the selected item has no address of that type itself, its sub-items are searched; the result names the " +
        "item whose address was set. Use list_hardware or device_item_info to find names first if unsure.")]
    public static string SetIoAddress(
        TiaSession session,
        [Description("Name of the device (station) the module belongs to, e.g. 'K451'")] string deviceName,
        [Description("'Input' or 'Output'")] string ioType,
        [Description("New start byte address, e.g. 0 for I0.0/IB0, 100 for IW100")] int startAddress,
        [Description("Name of the device item to modify, e.g. 'K461' or 'Control bytes'. Optional if itemPath is given; required with parentName.")] string? moduleName = null,
        [Description("Slash-separated path of item names from the head down, e.g. 'Rail/ak1.3-41F6/Control bytes'. Optional.")] string? itemPath = null,
        [Description("Name of a parent item (e.g. a breaker 'ak1.3-41F6'); moduleName is then searched only below it. Optional.")] string? parentName = null,
        [Description("Slot/position number of the target item within its container. Optional; disambiguates same-named items.")] int? positionNumber = null)
    {
        try
        {
            var device = FindDevice(session.Project, deviceName);

            if (!Enum.TryParse<AddressIoType>(ioType, true, out var parsedIoType))
                throw new ArgumentException($"Invalid ioType '{ioType}'. Use 'Input' or 'Output'.");

            DeviceItem module;
            if (!string.IsNullOrWhiteSpace(parentName))
            {
                if (!string.IsNullOrWhiteSpace(itemPath))
                    throw new ArgumentException("Pass either itemPath or parentName, not both.");
                if (string.IsNullOrWhiteSpace(moduleName))
                    throw new ArgumentException("parentName needs moduleName (the item to find below the parent).");
                var parent = FindItem(device, parentName, null, null);
                module = FindDescendant(parent, moduleName!, positionNumber);
            }
            else
            {
                module = FindItem(device, moduleName, itemPath, positionNumber);
            }

            var address = FindAddress(module, parsedIoType)
                ?? throw new InvalidOperationException($"Item '{module.Name}' has no address of IoType '{ioType}' anywhere in its sub-items.");

            var oldStart = address.StartAddress;
            address.StartAddress = startAddress;
            var owner = address.Parent as DeviceItem;
            var ownerNote = owner != null && owner != module ? $" (address belongs to sub-item '{owner.Name}')" : "";
            return $"Set {ioType} start address of '{module.Name}'{ownerNote} from {oldStart} to {startAddress}.";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.GetType().Name}: {ex.Message}" +
                   (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
        }
    }

    // Breadth-first search below parent: the shallowest match wins, same-named items at one level are an error.
    private static DeviceItem FindDescendant(DeviceItem parent, string name, int? positionNumber)
    {
        var level = parent.Items.ToList();
        while (level.Count > 0)
        {
            var matches = level
                .Where(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                               (positionNumber == null || item.PositionNumber == positionNumber))
                .ToList();
            if (matches.Count == 1) return matches[0];
            if (matches.Count > 1)
                throw new InvalidOperationException(
                    $"{matches.Count} items named '{name}' at the same level below '{parent.Name}'; pass positionNumber or itemPath.");
            level = level.SelectMany(item => item.Items).ToList();
        }
        throw new InvalidOperationException($"No item named '{name}' below '{parent.Name}'.");
    }

    private static Address? FindAddress(DeviceItem item, AddressIoType ioType)
    {
        var address = item.Addresses.FirstOrDefault(a => a.IoType == ioType);
        if (address != null) return address;

        foreach (DeviceItem sub in item.Items)
        {
            var found = FindAddress(sub, ioType);
            if (found != null) return found;
        }
        return null;
    }
}
