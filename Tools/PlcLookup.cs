using System.Xml.Linq;
using Siemens.Engineering;
using Siemens.Engineering.HW;
using Siemens.Engineering.HW.Features;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.Tags;

namespace TiaOpennessMcp.Tools;

/// <summary>
/// Shared lookups used by the tool classes. Not an MCP tool type itself.
/// </summary>
internal static class PlcLookup
{
    /// <summary>
    /// Yields every device in the project, including ones organized into project-tree folders.
    /// Project.Devices only contains ungrouped top-level devices — devices placed in a folder
    /// live under Project.DeviceGroups (itself recursive via DeviceUserGroup.Groups) instead.
    /// </summary>
    internal static IEnumerable<Device> AllDevices(Project project)
    {
        foreach (Device device in project.Devices)
            yield return device;
        // Devices in the project tree's "Ungrouped devices" folder are in neither of the other two collections.
        foreach (Device device in project.UngroupedDevicesGroup.Devices)
            yield return device;
        foreach (DeviceUserGroup group in project.DeviceGroups)
            foreach (Device device in AllDevicesInGroup(group))
                yield return device;
    }

    private static IEnumerable<Device> AllDevicesInGroup(DeviceUserGroup group)
    {
        foreach (Device device in group.Devices)
            yield return device;
        foreach (DeviceUserGroup sub in group.Groups)
            foreach (Device device in AllDevicesInGroup(sub))
                yield return device;
    }

    internal static Device FindDevice(Project project, string deviceName)
    {
        foreach (Device device in AllDevices(project))
        {
            if (device.Name.Equals(deviceName, StringComparison.OrdinalIgnoreCase))
                return device;
        }
        throw new InvalidOperationException($"No device named '{deviceName}' found.");
    }

    /// <summary>
    /// Walks all devices in the project (including ones in project-tree folders) and returns
    /// the first PlcSoftware found whose device/PLC name matches (or the first one at all, if
    /// no name given). Most single-PLC projects only need the no-name overload.
    /// </summary>
    internal static PlcSoftware FindPlcSoftware(Project project, string? plcName = null)
    {
        foreach (Device device in AllDevices(project))
        {
            if (plcName != null && !device.Name.Equals(plcName, StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (DeviceItem item in device.DeviceItems)
            {
                var softwareContainer = item.GetService<SoftwareContainer>();
                if (softwareContainer?.Software is PlcSoftware plcSoftware)
                    return plcSoftware;
            }
        }

        throw new InvalidOperationException(
            plcName == null
                ? "No PLC software found in this project."
                : $"No PLC device named '{plcName}' found.");
    }

    /// <summary>
    /// The head item of a station: the IM/COM800 head at slot 0 inside the top-level Rack_/Rail container
    /// (e.g. 'ak1.3-601U2' under 'Rail'). A top-level item that is not a rack or rail is the head itself.
    /// </summary>
    internal static DeviceItem? HeadItemOf(Device device)
    {
        var top = device.Items.FirstOrDefault();
        if (top == null)
            return null;
        if (!IsRailContainer(top.Name))
            return top;
        return top.Items.FirstOrDefault(i => i.PositionNumber == 0) ?? top.Items.FirstOrDefault() ?? top;
    }

    internal static bool IsRailContainer(string name) =>
        name.StartsWith("Rack_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Rail_", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Rack", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Rail", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves a device item. Either a slash-separated itemPath from the head down ('Rail/ak1.1-k723'), or a bare
    /// itemName searched breadth-first, so the shallowest match wins (the head beats a same-named child). Two matches
    /// at the same depth are an error. positionNumber narrows matches to one slot; with itemPath it applies to the last segment.
    /// </summary>
    internal static DeviceItem FindItem(Device device, string? itemName, string? itemPath, int? positionNumber)
    {
        if (!string.IsNullOrWhiteSpace(itemPath))
        {
            var segments = itemPath!.Split('/').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
            IEnumerable<DeviceItem> level = device.Items;
            DeviceItem? found = null;
            for (var i = 0; i < segments.Length; i++)
            {
                var segment = segments[i];
                var isLast = i == segments.Length - 1;
                var matches = level.Where(item =>
                        item.Name.Equals(segment, StringComparison.OrdinalIgnoreCase) &&
                        (!isLast || positionNumber == null || item.PositionNumber == positionNumber))
                    .ToList();
                if (matches.Count == 0)
                    throw new InvalidOperationException($"No item '{segment}' on the path '{itemPath}' of device '{device.Name}'.");
                if (matches.Count > 1)
                    throw new InvalidOperationException($"{matches.Count} items named '{segment}' on the path '{itemPath}'; add positionNumber to choose one.");
                found = matches[0];
                level = found.Items;
            }
            return found ?? throw new InvalidOperationException("itemPath is empty.");
        }

        if (string.IsNullOrWhiteSpace(itemName))
            throw new InvalidOperationException("Pass itemName or itemPath.");

        var currentLevel = device.Items.ToList();
        while (currentLevel.Count > 0)
        {
            var matches = currentLevel
                .Where(item => item.Name.Equals(itemName, StringComparison.OrdinalIgnoreCase) &&
                               (positionNumber == null || item.PositionNumber == positionNumber))
                .ToList();
            if (matches.Count == 1)
                return matches[0];
            if (matches.Count > 1)
                throw new InvalidOperationException(
                    $"{matches.Count} items named '{itemName}' at the same level of '{device.Name}'; pass itemPath (e.g. 'Rail/{itemName}') or positionNumber.");
            currentLevel = currentLevel.SelectMany(item => item.Items).ToList();
        }
        throw new InvalidOperationException(
            positionNumber == null
                ? $"No device item named '{itemName}' found on device '{device.Name}'."
                : $"No device item named '{itemName}' at position {positionNumber} on device '{device.Name}'.");
    }

    internal static PlcBlock? FindBlock(PlcBlockGroup group, string name)
    {
        var block = group.Blocks.Find(name);
        if (block != null) return block;
        foreach (PlcBlockUserGroup sub in group.Groups)
        {
            block = FindBlock(sub, name);
            if (block != null) return block;
        }
        return null;
    }

    internal static PlcTagTable? FindTagTable(PlcTagTableGroup group, string name)
    {
        var table = group.TagTables.Find(name);
        if (table != null) return table;
        foreach (PlcTagTableUserGroup sub in group.Groups)
        {
            table = FindTagTable(sub, name);
            if (table != null) return table;
        }
        return null;
    }

    /// <summary>
    /// V19 Openness has no writable Name on PlcTagTable / PlcTag (set_Name and SetAttribute("Name") both throw
    /// EngineeringNotSupportedException), so a rename goes through SimaticML: export the table, patch the names,
    /// re-import. A table rename deletes the old table first (tag names are unique per PLC, so both cannot exist)
    /// and restores it from the backup export if the import fails. Tag renames re-import over the same table.
    /// Blocks that refer to a renamed tag by name are NOT updated by Openness.
    /// </summary>
    internal static PlcTagTable RewriteTagTable(PlcTagTable table, string? newTableName,
        IDictionary<string, string>? tagRenames)
    {
        var group = table.Parent as PlcTagTableGroup
                    ?? throw new InvalidOperationException("Cannot find the folder that holds this tag table.");
        if (newTableName != null && table.IsDefault)
            throw new InvalidOperationException("The default tag table cannot be renamed (it cannot be deleted and re-imported).");

        var dir = Path.Combine(Path.GetTempPath(), "tia-openness-export");
        Directory.CreateDirectory(dir);
        var id = Guid.NewGuid().ToString("N");
        var original = new FileInfo(Path.Combine(dir, $"rename-backup-{id}.xml"));
        var patched = new FileInfo(Path.Combine(dir, $"rename-patched-{id}.xml"));

        table.Export(original, ExportOptions.WithDefaults);
        var doc = XDocument.Load(original.FullName);
        // The export's root is <Document>; the table is its SW.Tags.PlcTagTable child.
        var root = doc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "SW.Tags.PlcTagTable")
                   ?? throw new InvalidOperationException("Exported XML has no SW.Tags.PlcTagTable element.");

        XElement? Child(XElement? parent, string localName) =>
            parent?.Elements().FirstOrDefault(e => e.Name.LocalName == localName);

        if (newTableName != null)
            (Child(Child(root, "AttributeList"), "Name")
             ?? throw new InvalidOperationException("Tag table name not found in exported XML.")).Value = newTableName;

        if (tagRenames != null)
        {
            var tags = Child(root, "ObjectList")?.Elements().Where(e => e.Name.LocalName == "SW.Tags.PlcTag") ?? Enumerable.Empty<XElement>();
            var pending = new HashSet<string>(tagRenames.Keys);
            foreach (var tag in tags)
            {
                var nameEl = Child(Child(tag, "AttributeList"), "Name");
                if (nameEl != null && tagRenames.TryGetValue(nameEl.Value, out var renamed))
                {
                    pending.Remove(nameEl.Value);
                    nameEl.Value = renamed;
                }
            }
            if (pending.Count > 0)
                throw new InvalidOperationException($"Tag(s) not found in exported XML: {string.Join(", ", pending)}.");
        }
        doc.Save(patched.FullName);

        var deleteFirst = newTableName != null;
        if (deleteFirst) table.Delete();
        try
        {
            var imported = group.TagTables.Import(patched, deleteFirst ? ImportOptions.None : ImportOptions.Override);
            return imported.FirstOrDefault() ?? throw new InvalidOperationException("Import returned no tag table.");
        }
        catch
        {
            if (deleteFirst)
            {
                try { group.TagTables.Import(original, ImportOptions.None); }
                catch (Exception restoreEx)
                {
                    throw new InvalidOperationException(
                        $"Import failed and the original table could not be restored ({restoreEx.Message}). Backup: {original.FullName}");
                }
            }
            throw;
        }
    }

    private static void CollectFolderPaths(PlcTagTableGroup group, string path, List<string> folders)
    {
        foreach (PlcTagTableUserGroup sub in group.Groups)
        {
            var subPath = $"{path}{sub.Name}";
            folders.Add(subPath);
            CollectFolderPaths(sub, subPath + "/", folders);
        }
    }

    /// <summary>
    /// V19 Openness cannot set PlcTagTableUserGroup.Name, so a folder rename creates a sibling folder with the new
    /// name, moves every table (and empty subfolder) over via SimaticML export/import, and deletes the old folder.
    /// Every table is exported to a backup file first; if anything fails the old folder tree is rebuilt from the
    /// backups. Blocks are unaffected (tag names do not change). Returns the number of tables moved.
    /// </summary>
    internal static int RenameTagTableFolderViaXml(PlcTagTableUserGroup folder, string newName)
    {
        var parent = folder.Parent as PlcTagTableGroup
                     ?? throw new InvalidOperationException("Cannot find the parent folder.");
        var oldName = folder.Name;
        if (parent.Groups.Any(g => g.Name.Equals(newName, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"A folder named '{newName}' already exists next to '{oldName}'.");

        var tables = AllTagTables(folder).ToList();
        var subFolders = new List<string>();
        CollectFolderPaths(folder, "", subFolders);

        var dir = Path.Combine(Path.GetTempPath(), "tia-openness-export", $"folder-rename-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var backups = new List<(string Folder, FileInfo File)>();
        var i = 0;
        foreach (var (path, table) in tables)
        {
            var file = new FileInfo(Path.Combine(dir, $"{i++}.xml"));
            table.Export(file, ExportOptions.WithDefaults);
            backups.Add((path, file));
        }

        void Rebuild(string name)
        {
            var root = parent.Groups.Find(name) ?? parent.Groups.Create(name);
            foreach (var sub in subFolders)
                FindTagTableFolder(root, sub, create: true);
            foreach (var (path, file) in backups)
            {
                var target = path.Length == 0 ? root : FindTagTableFolder(root, path.TrimEnd('/'), create: true)!;
                target.TagTables.Import(file, ImportOptions.None);
            }
        }

        folder.Delete();
        try
        {
            Rebuild(newName);
        }
        catch (Exception ex)
        {
            try
            {
                parent.Groups.Find(newName)?.Delete();
                Rebuild(oldName);
            }
            catch (Exception restoreEx)
            {
                throw new InvalidOperationException(
                    $"Rename failed ({ex.Message}) and the original folder could not be restored ({restoreEx.Message}). Backups: {dir}");
            }
            throw new InvalidOperationException($"Rename failed ({ex.Message}); the original folder was restored.");
        }
        return tables.Count;
    }

    internal static PlcTagTable RequireTagTable(PlcSoftware plc, string name) =>
        FindTagTable(plc.TagTableGroup, name)
        ?? throw new InvalidOperationException($"No tag table named '{name}' found.");

    /// <summary>Every tag table under the group, with its folder path ('' at the root, otherwise 'A/B/').</summary>
    internal static IEnumerable<(string Folder, PlcTagTable Table)> AllTagTables(PlcTagTableGroup group, string path = "")
    {
        foreach (PlcTagTable table in group.TagTables)
            yield return (path, table);
        foreach (PlcTagTableUserGroup sub in group.Groups)
            foreach (var entry in AllTagTables(sub, $"{path}{sub.Name}/"))
                yield return entry;
    }

    /// <summary>Every tag table, or only the named one (with its folder path), for the list tools.</summary>
    internal static IEnumerable<(string Folder, PlcTagTable Table)> TablesToList(PlcSoftware plc, string? tableName)
    {
        var all = AllTagTables(plc.TagTableGroup);
        if (string.IsNullOrWhiteSpace(tableName))
            return all;
        var match = all.Where(t => t.Table.Name.Equals(tableName, StringComparison.OrdinalIgnoreCase)).Take(1).ToList();
        return match.Count > 0 ? match : throw new InvalidOperationException($"No tag table named '{tableName}' found.");
    }

    internal static PlcTag? FindTagInAllTables(PlcTagTableGroup group, string name)
    {
        foreach (var (_, table) in AllTagTables(group))
        {
            var tag = table.Tags.Find(name);
            if (tag != null) return tag;
        }
        return null;
    }

    /// <summary>
    /// Walks a slash-separated tag table folder path ('Motors/Cabinet1'). With create, missing levels are created;
    /// without it, a missing level returns null.
    /// </summary>
    internal static PlcTagTableUserGroup? FindTagTableFolder(PlcTagTableGroup root, string folderPath, bool create)
    {
        var segments = folderPath.Split('/').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
        if (segments.Length == 0)
            throw new InvalidOperationException("folder path is empty.");

        PlcTagTableUserGroup? group = null;
        var level = root.Groups;
        foreach (var segment in segments)
        {
            group = level.Find(segment) ?? (create ? level.Create(segment) : null);
            if (group == null) return null;
            level = group.Groups;
        }
        return group;
    }

    /// <summary>Resolves 'comment' to the editing language and 'comment.de-DE' to that project language.</summary>
    internal static Language ResolveCommentLanguage(LanguageSettings languages, string key)
    {
        if (key == "comment")
            return languages.EditingLanguage
                   ?? throw new InvalidOperationException("the project has no editing language set");
        var culture = key.Substring("comment.".Length);
        return languages.Languages.FirstOrDefault(l => l.Culture.Name.Equals(culture, StringComparison.OrdinalIgnoreCase))
               ?? throw new InvalidOperationException($"language '{culture}' is not in the project");
    }

    internal static void SetText(MultilingualText text, Language language, string value)
    {
        var item = text.Items.Find(language)
                   ?? throw new InvalidOperationException(
                       $"no comment text for '{language.Culture.Name}'; is that language active in the project?");
        item.Text = value;
    }

    internal static string GetText(MultilingualText text, Language? language)
    {
        var item = language != null ? text.Items.Find(language) : null;
        return (item ?? text.Items.FirstOrDefault())?.Text ?? "";
    }

    /// <summary>Text cleaned for one tab-separated output line.</summary>
    internal static string OneLine(string text) =>
        text.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");

    /// <summary>Enum.Parse that names the valid values when the text matches none (the stock message does not).</summary>
    internal static object ParseEnum(Type enumType, string value)
    {
        try
        {
            return Enum.Parse(enumType, value, ignoreCase: true);
        }
        catch (ArgumentException)
        {
            var valid = string.Join(", ", Enum.GetNames(enumType));
            throw new ArgumentException($"'{value}' is not a valid {enumType.Name}. Valid values: {valid}.");
        }
    }

    internal static string ErrorText(Exception ex) =>
        $"ERROR: {ex.GetType().Name}: {ex.Message}" +
        (ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "");
}
