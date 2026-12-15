using System.Xml.Linq;
using Siemens.Engineering;
using Siemens.Engineering.Compiler;
using Siemens.Engineering.CrossReference;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.Tags;
using static TiaOpennessMcp.Tools.PlcLookup;

namespace TiaOpennessMcp.Tools;

/// <summary>
/// V19 Openness cannot rename a tag in place, so a rename re-imports its table under the new name. Blocks refer to
/// tags by name, so they would break ("Tag 'X' not defined"). This finds the blocks that use the tag (cross
/// references), exports and patches them BEFORE the rename (TIA cannot export a block that is already broken), and
/// re-imports them AFTER it.
/// </summary>
internal sealed class TagReferenceUpdater
{
    private sealed class PendingBlock
    {
        public PendingBlock(string name, PlcBlockGroup group, FileInfo patchedFile, int occurrences)
        {
            Name = name; Group = group; PatchedFile = patchedFile; Occurrences = occurrences;
        }
        public string Name { get; }
        public PlcBlockGroup Group { get; }
        public FileInfo PatchedFile { get; }
        public int Occurrences { get; }
    }

    private readonly List<PendingBlock> pending = new();
    private readonly List<string> warnings = new();

    /// <summary>Exports and patches every block that uses <paramref name="tag"/>. Call before renaming.</summary>
    public static TagReferenceUpdater Prepare(PlcSoftware plc, PlcTag tag, string oldName, string newName)
    {
        var updater = new TagReferenceUpdater();
        List<string> blockNames;
        try
        {
            blockNames = FindReferencingBlockNames(tag);
        }
        catch (Exception ex)
        {
            updater.warnings.Add($"could not read cross-references, so blocks were not updated ({ex.Message})");
            return updater;
        }

        var dir = Path.Combine(Path.GetTempPath(), "tia-openness-export", $"tag-rename-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var i = 0;
        foreach (var blockName in blockNames)
        {
            try
            {
                var block = FindBlock(plc.BlockGroup, blockName);
                if (block == null) continue; // reference from something that is not a program block
                if (block.Parent is not PlcBlockGroup group)
                    throw new InvalidOperationException("cannot find the block's folder");

                if (!block.IsConsistent)
                {
                    var compilable = block.GetService<ICompilable>()
                        ?? throw new InvalidOperationException("block is inconsistent and cannot be compiled");
                    var compiled = compilable.Compile();
                    if (compiled.ErrorCount > 0)
                        throw new InvalidOperationException($"block is inconsistent and does not compile ({compiled.ErrorCount} errors)");
                }

                var file = new FileInfo(Path.Combine(dir, $"{i++}.xml"));
                block.Export(file, ExportOptions.WithDefaults);
                var doc = XDocument.Load(file.FullName);
                var count = Patch(doc, oldName, newName);
                if (count == 0)
                {
                    updater.warnings.Add($"{blockName}: uses '{oldName}' but no symbolic access was found in its XML; check it");
                    continue;
                }
                var patched = new FileInfo(Path.Combine(dir, $"{i++}.xml"));
                doc.Save(patched.FullName);
                updater.pending.Add(new PendingBlock(blockName, group, patched, count));
            }
            catch (Exception ex)
            {
                updater.warnings.Add($"{blockName}: not updated ({ex.Message})");
            }
        }
        return updater;
    }

    /// <summary>Re-imports the patched blocks. Call after the rename. Returns a summary to append to the result.</summary>
    public string Apply()
    {
        var updated = new List<string>();
        foreach (var p in pending)
        {
            try
            {
                p.Group.Blocks.Import(p.PatchedFile, ImportOptions.Override);
                updated.Add($"{p.Name} ({p.Occurrences})");
            }
            catch (Exception ex)
            {
                warnings.Add($"{p.Name}: re-import failed ({ex.Message})");
            }
        }

        var parts = new List<string>();
        if (updated.Count > 0) parts.Add($"updated blocks: {string.Join(", ", updated)}");
        if (warnings.Count > 0) parts.Add($"WARNING: {string.Join("; ", warnings)}");
        return string.Join(" | ", parts);
    }

    /// <summary>The program blocks that use the tag (what a rename would re-import). Empty if the cross references cannot be read.</summary>
    public static List<PlcBlock> FindReferencingBlocks(PlcSoftware plc, PlcTag tag)
    {
        var blocks = new List<PlcBlock>();
        try
        {
            foreach (var name in FindReferencingBlockNames(tag))
                if (FindBlock(plc.BlockGroup, name) is { } block)
                    blocks.Add(block);
        }
        catch
        {
            // Prepare() reports unreadable cross references; here an empty list just means nothing extra to check.
        }
        return blocks;
    }

    private static List<string> FindReferencingBlockNames(PlcTag tag)
    {
        var names = new List<string>();
        var service = tag.GetService<CrossReferenceService>();
        if (service == null) return names;
        var result = service.GetCrossReferences(CrossReferenceFilter.AllObjects);
        foreach (SourceObject source in result.Sources)
            Collect(source, names);
        return names;
    }

    private static void Collect(SourceObject source, List<string> names)
    {
        foreach (ReferenceObject reference in source.References)
            if (!names.Contains(reference.Name, StringComparer.OrdinalIgnoreCase))
                names.Add(reference.Name);
        foreach (SourceObject child in source.Children)
            Collect(child, names);
    }

    /// <summary>
    /// Renames the tag in every global-variable access: Access Scope="GlobalVariable" / Symbol / first Component.
    /// (Later Components are struct members.) Works for LAD, FBD and SCL sources alike.
    /// </summary>
    private static int Patch(XDocument doc, string oldName, string newName)
    {
        var count = 0;
        foreach (var access in doc.Descendants().Where(e => e.Name.LocalName == "Access"
                                                            && (string?)e.Attribute("Scope") == "GlobalVariable"))
        {
            var symbol = access.Elements().FirstOrDefault(e => e.Name.LocalName == "Symbol");
            var first = symbol?.Elements().FirstOrDefault(e => e.Name.LocalName == "Component");
            var nameAttr = first?.Attribute("Name");
            if (nameAttr != null && nameAttr.Value == oldName)
            {
                nameAttr.Value = newName;
                count++;
            }
        }
        return count;
    }
}
