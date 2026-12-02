using System.ComponentModel;
using System.Linq;
using System.Text;
using ModelContextProtocol.Server;
using Siemens.Engineering;
using Siemens.Engineering.HW;
using Siemens.Engineering.HW.Features;
using static TiaOpennessMcp.Tools.PlcLookup;

namespace TiaOpennessMcp.Tools;

[McpServerToolType]
public static class NetworkTools
{
    /// <summary>Yields every device item below (and including) the given one that exposes a NetworkInterface.</summary>
    private static IEnumerable<(DeviceItem Item, NetworkInterface Interface)> InterfacesOf(DeviceItem item)
    {
        var ni = item.GetService<NetworkInterface>();
        if (ni != null)
            yield return (item, ni);
        foreach (DeviceItem sub in item.DeviceItems)
            foreach (var found in InterfacesOf(sub))
                yield return found;
    }

    private static List<(DeviceItem Item, NetworkInterface Interface)> InterfacesOf(Device device)
    {
        var result = new List<(DeviceItem, NetworkInterface)>();
        foreach (DeviceItem item in device.DeviceItems)
            result.AddRange(InterfacesOf(item));
        return result;
    }

    private static string NodeAttr(Node node, string attribute)
    {
        try { return node.GetAttribute(attribute) as string ?? "?"; }
        catch { return "?"; }
    }

    private static string NodeAddress(Node node) =>
        $"{NodeAttr(node, "Address")} mask={NodeAttr(node, "SubnetMask")}";

    /// <summary>'ParentItem/ItemName', e.g. 'PLC_1/PROFINET interface_1' — disambiguates the two CPUs of an R/H system.</summary>
    private static string QualifiedName(DeviceItem item) =>
        item.Parent is DeviceItem parent ? $"{parent.Name}/{item.Name}" : item.Name;

    /// <summary>
    /// Names of all devices whose IO device interface is assigned to the given IO system. IoConnector.Parent
    /// can't be walked up to the owning Device reliably, so scan the project's devices instead.
    /// </summary>
    private static List<string> DevicesOn(Project project, IoSystem system)
    {
        var result = new List<string>();
        foreach (var device in AllDevices(project))
        {
            foreach (var (_, ni) in InterfacesOf(device))
            {
                foreach (IoConnector connector in ni.IoConnectors)
                {
                    var s = connector.ConnectedToIoSystem;
                    if (s != null && s.Number == system.Number && s.Name == system.Name &&
                        s.Subnet?.Name == system.Subnet?.Name &&
                        !result.Contains(device.Name, StringComparer.OrdinalIgnoreCase))
                        result.Add(device.Name);
                }
            }
        }
        return result;
    }

    [McpServerTool, Description(
        "Lists every PROFINET IO controller interface and IO device interface in the project: which IO system each " +
        "controller owns (name, number, subnet), which devices are connected to it, and which IO system each " +
        "IO device is currently assigned to. Use this before set_io_controller / move_io_devices to see the current " +
        "assignment, and afterwards to verify it.")]
    public static string ListIoSystems(
        TiaSession session,
        [Description("Optional device name to restrict the listing to; omit for the whole project")] string? deviceName = null)
    {
        try
        {
            var lines = new List<string>();
            var devices = deviceName == null
                ? AllDevices(session.Project).ToList()
                : new List<Device> { FindDevice(session.Project, deviceName) };

            foreach (var device in devices)
            {
                foreach (var (item, ni) in InterfacesOf(device))
                {
                    if (ni.IoControllers.Count == 0 && ni.IoConnectors.Count == 0)
                        continue;

                    var subnets = string.Join(", ", ni.Nodes.Select(n => (n.ConnectedSubnet?.Name ?? "<no subnet>") + " ip=" + NodeAddress(n)));
                    lines.Add($"{device.Name} / {QualifiedName(item)}\tsubnet=[{subnets}]");

                    foreach (IoController controller in ni.IoControllers)
                    {
                        var sys = controller.IoSystem;
                        if (sys == null)
                        {
                            lines.Add("  controller: <no IO system>");
                            continue;
                        }
                        var members = string.Join(", ", DevicesOn(session.Project, sys));
                        lines.Add($"  controller: IO system '{sys.Name}' (#{sys.Number}) subnet={sys.Subnet?.Name ?? "<none>"} " +
                                  $"tiaCount={sys.ConnectedIoDevices.Count} resolved={DevicesOn(session.Project, sys).Count} devices=[{members}]");
                    }

                    var connectorIndex = 0;
                    foreach (IoConnector connector in ni.IoConnectors)
                    {
                        var sys = connector.ConnectedToIoSystem;
                        lines.Add($"  device connector #{connectorIndex++}: {(sys == null ? "<not assigned>" : $"assigned to IO system '{sys.Name}' (#{sys.Number})")}");

                        // For a single-device query, also dump the connector's readable attributes to help diagnose odd cases.
                        if (deviceName != null)
                        {
                            try
                            {
                                foreach (var info in connector.GetAttributeInfos())
                                {
                                    string value;
                                    try { value = Convert.ToString(connector.GetAttribute(info.Name)) ?? "<null>"; }
                                    catch { value = "<unreadable>"; }
                                    lines.Add($"      {info.Name} = {value}");
                                }
                            }
                            catch (Exception ex) { lines.Add($"      (attributes unavailable: {ex.Message})"); }
                        }
                    }
                }
            }

            return lines.Count == 0 ? "No PROFINET IO controllers or devices found." : string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return Describe(ex);
        }
    }

    [McpServerTool, Description(
        "Sets the IP address and subnet mask of a device's PROFINET/Ethernet interface (its network node). " +
        "Typical use: give a new PLC an address and mask in the same network as the existing devices " +
        "(e.g. 192.168.24.43 / 255.255.254.0) BEFORE assigning IO devices to it. Note: TIA Portal may adjust " +
        "devices already connected to that PLC's IO system when the PLC's network changes — run list_io_systems " +
        "afterwards to verify every address. For R/H systems pass the CPU-qualified interface name, " +
        "e.g. 'PLC_1/PROFINET interface_1'.")]
    public static string SetNodeAddress(
        TiaSession session,
        [Description("Name of the device (station), e.g. 'S7-1500R/H system_1'")] string deviceName,
        [Description("New IP address, e.g. '192.168.24.43'")] string ipAddress,
        [Description("Subnet mask, e.g. '255.255.254.0'")] string subnetMask,
        [Description("Optional interface item name, e.g. 'PLC_1/PROFINET interface_1'; needed if the device has several interfaces with nodes")] string? interfaceName = null)
    {
        try
        {
            var device = FindDevice(session.Project, deviceName);
            var candidates = InterfacesOf(device)
                .Where(i => i.Interface.Nodes.Count > 0)
                .Where(i => interfaceName == null ||
                            i.Item.Name.Equals(interfaceName, StringComparison.OrdinalIgnoreCase) ||
                            QualifiedName(i.Item).Equals(interfaceName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (candidates.Count == 0)
                return $"ERROR: No network interface found on '{deviceName}'" + (interfaceName != null ? $" named '{interfaceName}'." : ".");
            if (candidates.Count > 1)
                return $"ERROR: '{deviceName}' has several interfaces ({string.Join(", ", candidates.Select(c => QualifiedName(c.Item)))}); specify interfaceName.";

            var node = candidates[0].Interface.Nodes[0];
            var before = NodeAddress(node);
            // IO devices take their mask from the controller's network and reject writes to it, so only write when different.
            if (NodeAttr(node, "SubnetMask") != subnetMask)
                node.SetAttribute("SubnetMask", subnetMask);
            node.SetAttribute("Address", ipAddress);
            return $"OK: {deviceName} / {QualifiedName(candidates[0].Item)}: was ip={before}, now ip={NodeAddress(node)}.";
        }
        catch (Exception ex)
        {
            return Describe(ex);
        }
    }

    [McpServerTool, Description(
        "Reads or writes an attribute of a device's network interface, e.g. 'InterfaceOperatingMode' (the PROFINET " +
        "'Operating mode' / 'IO device' setting). Without a value it returns the current value; with a value it writes " +
        "it, parsing enum attributes by name. Omit attributeName (or pass '*') to list every attribute of the interface " +
        "with its current value, plus the attributes of its IO connectors (redundancy-related settings) and IO controllers.")]
    public static string InterfaceAttribute(
        TiaSession session,
        [Description("Name of the device (station), e.g. 'ak1.3-601U2'")] string deviceName,
        [Description("Attribute name, e.g. 'InterfaceOperatingMode'. Omit or '*' to list all attributes.")] string? attributeName = null,
        [Description("Optional new value. Omit to only read the current value.")] string? value = null,
        [Description("Optional interface item name, e.g. 'PROFINET'; needed if the device has several interfaces")] string? interfaceName = null)
    {
        try
        {
            var device = FindDevice(session.Project, deviceName);
            var candidates = InterfacesOf(device)
                .Where(i => interfaceName == null ||
                            i.Item.Name.Equals(interfaceName, StringComparison.OrdinalIgnoreCase) ||
                            QualifiedName(i.Item).Equals(interfaceName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (candidates.Count == 0)
                return $"ERROR: No network interface found on '{deviceName}'" + (interfaceName != null ? $" named '{interfaceName}'." : ".");
            if (candidates.Count > 1)
                return $"ERROR: '{deviceName}' has several interfaces ({string.Join(", ", candidates.Select(c => QualifiedName(c.Item)))}); specify interfaceName.";

            var ni = candidates[0].Interface;
            if (string.IsNullOrWhiteSpace(attributeName) || attributeName == "*")
                return ListAllAttributes(deviceName, QualifiedName(candidates[0].Item), ni);

            var before = ni.GetAttribute(attributeName);
            var label = $"{deviceName} / {QualifiedName(candidates[0].Item)} / {attributeName}";
            if (value == null)
                return $"OK: {label} = {before} ({before?.GetType().Name}).";

            var typed = before is Enum
                ? Enum.Parse(before.GetType(), value, ignoreCase: true)
                : Convert.ChangeType(value, before?.GetType() ?? typeof(string));
            ni.SetAttribute(attributeName, typed);
            return $"OK: {label} was {before}, now {ni.GetAttribute(attributeName)}.";
        }
        catch (Exception ex)
        {
            return Describe(ex);
        }
    }

    [McpServerTool, Description(
        "Assigns one or more PROFINET IO devices to a different IO controller (e.g. a new PLC), i.e. the " +
        "'Not assigned' / 'Assign IO controller' step in the network view. Each device is detached from its " +
        "current IO system, moved onto the controller's subnet if it isn't already there (its IP address is " +
        "re-applied afterwards), and connected to the controller's IO system. If the controller has no IO system " +
        "yet, one is created (createIoSystemIfMissing). The controller's PROFINET interface must already be " +
        "connected to a subnet. Returns one OK/ERROR line per device, so one failure doesn't abort the rest. " +
        "To move every device off an old PLC at once, use move_io_devices instead.")]
    public static string SetIoController(
        TiaSession session,
        [Description("Comma-separated names of the IO devices (stations) to assign, e.g. 'K451,K452,K453'")] string deviceNames,
        [Description("Name of the device (station) that is the new IO controller, e.g. 'PLC_2'")] string controllerDeviceName,
        [Description("Optional name of the controller's PROFINET interface item, only needed if the controller has several (e.g. 'PROFINET interface_1')")] string? controllerInterfaceName = null,
        [Description("Name for the IO system if one has to be created; defaults to '<controller> PROFINET IO-System'")] string? newIoSystemName = null,
        [Description("Create an IO system on the controller if it has none yet (default true)")] bool createIoSystemIfMissing = true)
    {
        try
        {
            var names = deviceNames.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(n => n.Trim()).Where(n => n.Length > 0).ToList();
            if (names.Count == 0)
                return "ERROR: No device names given.";

            var target = ResolveIoSystem(session.Project, controllerDeviceName, controllerInterfaceName,
                newIoSystemName, createIoSystemIfMissing, out var header);
            return header + AssignAll(session.Project, names, controllerDeviceName, target);
        }
        catch (Exception ex)
        {
            return Describe(ex);
        }
    }

    [McpServerTool, Description(
        "Moves ALL PROFINET IO devices currently assigned to one IO controller over to another one — the typical " +
        "step when replacing a PLC. Devices keep their names and IP addresses. The new controller's PROFINET " +
        "interface must already be connected to a subnet; if it has no IO system yet, one is created. " +
        "Run list_io_systems first to review what will move, and again afterwards to verify.")]
    public static string MoveIoDevices(
        TiaSession session,
        [Description("Name of the old IO controller device (station), e.g. 'PLC_1'")] string fromControllerDeviceName,
        [Description("Name of the new IO controller device (station), e.g. 'PLC_2'")] string toControllerDeviceName,
        [Description("Optional name of the old controller's PROFINET interface item, if it has several")] string? fromInterfaceName = null,
        [Description("Optional name of the new controller's PROFINET interface item, if it has several")] string? toInterfaceName = null,
        [Description("Name for the IO system if one has to be created on the new controller")] string? newIoSystemName = null)
    {
        try
        {
            var from = ResolveIoSystem(session.Project, fromControllerDeviceName, fromInterfaceName, null, false, out _);
            var names = DevicesOn(session.Project, from)
                .Where(n => !n.Equals(toControllerDeviceName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (names.Count == 0)
                return $"No IO devices are assigned to '{fromControllerDeviceName}'.";

            var target = ResolveIoSystem(session.Project, toControllerDeviceName, toInterfaceName,
                newIoSystemName, true, out var header);
            return header + AssignAll(session.Project, names, toControllerDeviceName, target);
        }
        catch (Exception ex)
        {
            return Describe(ex);
        }
    }

    [McpServerTool, Description(
        "For S7-1500 R/H systems: assigns IO devices to the SECOND CPU as well. Every device in an R/H system must be " +
        "assigned to both CPUs (TIA error: 'The device must be assigned to both PLCs of the R/H-System'), which means " +
        "each IO device's second IO connector is connected to an IO system on the second CPU's PROFINET interface. " +
        "Creates that IO system if it doesn't exist, then connects the second connector of every device currently " +
        "assigned to the primary CPU's IO system (or only the devices listed). Devices keep their IP address and mask. " +
        "Returns one OK/ERROR line per device. Run move_io_devices / set_io_controller first for the primary CPU.")]
    public static string AssignRedundantIoController(
        TiaSession session,
        [Description("Name of the R/H system device (station), e.g. 'S7-1500R/H system_1'")] string controllerDeviceName,
        [Description("Primary CPU's interface, e.g. 'PLC_1/PROFINET interface_1'")] string primaryInterfaceName,
        [Description("Second CPU's interface, e.g. 'PLC_2/PROFINET interface_1'")] string secondaryInterfaceName,
        [Description("Optional comma-separated device names; omit to use every device assigned to the primary CPU's IO system")] string? deviceNames = null,
        [Description("Name for the second CPU's IO system if it has to be created")] string? newIoSystemName = null)
    {
        try
        {
            var primary = ResolveIoSystem(session.Project, controllerDeviceName, primaryInterfaceName, null, false, out _);
            var secondary = ResolveIoSystem(session.Project, controllerDeviceName, secondaryInterfaceName,
                newIoSystemName, true, out var header);

            var names = deviceNames == null
                ? DevicesOn(session.Project, primary)
                : deviceNames.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(n => n.Trim()).Where(n => n.Length > 0).ToList();

            var sb = new StringBuilder(header);
            foreach (var name in names)
            {
                try { sb.AppendLine("OK: " + AssignSecondConnector(session.Project, name, primary, secondary)); }
                catch (Exception ex)
                {
                    sb.AppendLine($"ERROR: {name}: {ex.GetType().Name}: {ex.Message}" +
                                  (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : ""));
                }
            }
            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return Describe(ex);
        }
    }

    private static string AssignSecondConnector(Project project, string deviceName, IoSystem primary, IoSystem secondary)
    {
        var device = FindDevice(project, deviceName);
        var candidates = InterfacesOf(device).Where(i => i.Interface.IoConnectors.Count > 0).ToList();
        if (candidates.Count != 1)
            throw new InvalidOperationException($"expected exactly one IO device interface, found {candidates.Count}.");

        var ni = candidates[0].Interface;
        if (ni.IoConnectors.Count < 2)
            throw new InvalidOperationException("device has only one IO connector (not redundancy-capable); cannot be assigned to the second CPU.");

        bool Same(IoSystem? a, IoSystem b) =>
            a != null && a.Number == b.Number && a.Name == b.Name && a.Subnet?.Name == b.Subnet?.Name;

        IoConnector? other = null;
        foreach (IoConnector connector in ni.IoConnectors)
        {
            if (Same(connector.ConnectedToIoSystem, secondary))
                return $"{deviceName}: already assigned to '{secondary.Name}'.";
            if (other == null && !Same(connector.ConnectedToIoSystem, primary))
                other = connector;
        }
        if (other == null)
            throw new InvalidOperationException("no free IO connector found besides the one assigned to the primary CPU.");

        var node = ni.Nodes.FirstOrDefault();
        var address = node == null ? "?" : NodeAttr(node, "Address");
        var mask = node == null ? "?" : NodeAttr(node, "SubnetMask");

        other.ConnectToIoSystem(secondary);

        var note = "";
        if (node != null)
        {
            foreach (var (attribute, value) in new[] { ("SubnetMask", mask), ("Address", address) })
            {
                if (value == "?" || NodeAttr(node, attribute) == value) continue;
                try { node.SetAttribute(attribute, value); note += $" (restored {attribute} {value})"; }
                catch (Exception ex) { note += $" (could not restore {attribute} {value}: {ex.Message})"; }
            }
        }
        return $"{deviceName}: also assigned to IO system '{secondary.Name}', ip={NodeAttr(node!, "Address")}{note}.";
    }

    private static IoSystem ResolveIoSystem(
        Project project, string controllerDeviceName, string? interfaceName,
        string? newIoSystemName, bool createIfMissing, out string header)
    {
        var controllerDevice = FindDevice(project, controllerDeviceName);
        var candidates = InterfacesOf(controllerDevice)
            .Where(i => i.Interface.IoControllers.Count > 0)
            .Where(i => interfaceName == null ||
                        i.Item.Name.Equals(interfaceName, StringComparison.OrdinalIgnoreCase) ||
                        QualifiedName(i.Item).Equals(interfaceName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (candidates.Count == 0)
            throw new InvalidOperationException(
                $"Device '{controllerDeviceName}' has no PROFINET IO controller interface" +
                (interfaceName != null ? $" named '{interfaceName}'." : "."));
        if (candidates.Count > 1)
            throw new InvalidOperationException(
                $"Device '{controllerDeviceName}' has several IO controller interfaces ({string.Join(", ", candidates.Select(c => QualifiedName(c.Item)))}); " +
                "specify which one (use the 'CPU/interface' form if the interface names are identical).");

        var controller = candidates[0].Interface.IoControllers[0];
        var system = controller.IoSystem;
        header = "";

        if (system == null)
        {
            if (!createIfMissing)
                throw new InvalidOperationException($"'{controllerDeviceName}' has no IO system.");

            var systemName = newIoSystemName ?? $"{controllerDeviceName} PROFINET IO-System";
            system = controller.CreateIoSystem(systemName);
            header = $"Created IO system '{system.Name}' on '{controllerDeviceName}'.\n";
        }
        return system;
    }

    private static string AssignAll(Project project, List<string> deviceNames, string controllerDeviceName, IoSystem target)
    {
        var sb = new StringBuilder();
        foreach (var name in deviceNames)
        {
            try
            {
                sb.AppendLine("OK: " + AssignDevice(project, name, target));
            }
            catch (Exception ex)
            {
                sb.AppendLine($"ERROR: {name}: {ex.GetType().Name}: {ex.Message}" +
                              (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : ""));
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static string AssignDevice(Project project, string deviceName, IoSystem target)
    {
        var device = FindDevice(project, deviceName);
        var candidates = InterfacesOf(device).Where(i => i.Interface.IoConnectors.Count > 0).ToList();
        if (candidates.Count == 0)
            throw new InvalidOperationException("device has no PROFINET IO device interface.");
        if (candidates.Count > 1)
            throw new InvalidOperationException(
                $"device has several IO device interfaces ({string.Join(", ", candidates.Select(c => c.Item.Name))}); assign it manually.");

        var (item, ni) = candidates[0];
        var connector = ni.IoConnectors[0];

        if (connector.ConnectedToIoSystem != null && connector.ConnectedToIoSystem.Name == target.Name &&
            connector.ConnectedToIoSystem.Number == target.Number)
            return $"{deviceName}: already assigned to '{target.Name}'.";

        if (connector.ConnectedToIoSystem != null)
            connector.DisconnectFromIoSystem();

        var targetSubnet = target.Subnet
            ?? throw new InvalidOperationException($"IO system '{target.Name}' is not on a subnet — connect the controller's PROFINET interface to a subnet first.");

        var node = ni.Nodes.FirstOrDefault()
            ?? throw new InvalidOperationException("device interface has no network node.");

        var note = "";
        if (node.ConnectedSubnet == null || node.ConnectedSubnet.Name != targetSubnet.Name)
        {
            // Keep the device's IP address and subnet mask across the subnet change; TIA rewrites them to
            // match the new subnet on reconnect (e.g. a /23 network becomes the target interface's /24).
            var address = NodeAttr(node, "Address");
            var mask = NodeAttr(node, "SubnetMask");

            if (node.ConnectedSubnet != null)
                node.DisconnectFromSubnet();
            node.ConnectToSubnet(targetSubnet);

            // Mask first, so the address is validated against the right network.
            foreach (var (attribute, value) in new[] { ("SubnetMask", mask), ("Address", address) })
            {
                if (value == "?" || NodeAttr(node, attribute) == value) continue;
                try { node.SetAttribute(attribute, value); }
                catch (Exception ex) { note += $" (could not restore {attribute} {value}: {ex.Message})"; }
            }
            note = $" (moved to subnet '{targetSubnet.Name}', kept ip={address} mask={mask}){note}";
        }

        connector.ConnectToIoSystem(target);
        return $"{deviceName}: assigned to IO system '{target.Name}'{note}.";
    }

    /// <summary>Every attribute of an interface, then those of its IO connectors and IO controllers, with current values.</summary>
    private static string ListAllAttributes(string deviceName, string interfaceLabel, NetworkInterface ni)
    {
        var lines = new List<string> { $"OK: {deviceName} / {interfaceLabel} attributes:" };
        AppendAttributes(lines, "  ", ni);

        for (var i = 0; i < ni.IoConnectors.Count; i++)
        {
            var connector = ni.IoConnectors[i];
            lines.Add($"  IoConnector #{i}:");
            AppendAttributes(lines, "    ", connector);
        }
        for (var i = 0; i < ni.IoControllers.Count; i++)
        {
            var controller = ni.IoControllers[i];
            lines.Add($"  IoController #{i}:");
            AppendAttributes(lines, "    ", controller);
        }
        return string.Join("\n", lines);
    }

    private static void AppendAttributes(List<string> lines, string indent, IEngineeringObject target)
    {
        try
        {
            foreach (var info in target.GetAttributeInfos())
            {
                string value;
                try { value = Convert.ToString(target.GetAttribute(info.Name)) ?? "<null>"; }
                catch (Exception ex) { value = $"<{ex.GetType().Name}>"; }
                lines.Add($"{indent}{info.Name} = {value}");
            }
        }
        catch (Exception ex) { lines.Add($"{indent}(attributes unavailable: {ex.Message})"); }
    }

    private static string Describe(Exception ex) =>
        $"ERROR: {ex.GetType().Name}: {ex.Message}" +
        (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
}
