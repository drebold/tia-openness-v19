using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace TiaOpennessMcp;

public class Program
{
    // Siemens.Engineering.dll (V19, single assembly) is not copied next to the exe
    // (Private=false in the csproj), so it must be resolved at runtime.
    // Must be registered before any Openness type is touched.
    private const string OpennessDir = @"C:\Program Files\Siemens\Automation\Portal V19\PublicAPI\V19";

    // Sent to every MCP client, so it applies from any folder.
    private const string ServerInstructions =
        "TIA Portal Openness (V19). VERSION CONTROL: before editing blocks or tag tables, call vci_list to see whether the project " +
        "has VCI workspaces. If the object is mapped, do NOT use export/import to change it (import_block_xml, import_tag_table_xml " +
        "with overwrite, rename_tag_table, rename_tag_table_folder, edit_tags renames): replacing an object breaks its VCI mapping. " +
        "Instead edit the mapped file in the workspace folder, call vci_sync with direction WorkspaceToProject, then compile. " +
        "Those tools refuse mapped objects with a BLOCKED message unless allowBreakVci=true; when you see BLOCKED, ask the user " +
        "before overriding, and never set allowBreakVci on your own. If the project has VCI workspaces but the block you are about " +
        "to change is in none of them (export_block_xml and export_block_as_scl then add a NOTE), ask the user whether to add it " +
        "(vci_map_objects) before you change it; never add it without asking.";

    public static async Task Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (_, resolveArgs) =>
        {
            var name = new AssemblyName(resolveArgs.Name).Name;
            if (name is null || !name.StartsWith("Siemens.Engineering", StringComparison.OrdinalIgnoreCase))
                return null;
            var path = Path.Combine(OpennessDir, name + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        };

        var builder = Host.CreateApplicationBuilder(args);

        // MCP server logs must NOT go to stdout (that's the protocol channel) — send to stderr instead.
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = Microsoft.Extensions.Logging.LogLevel.Trace);

        // TiaSession is a singleton: it holds the live connection to one open TIA Portal instance/project.
        builder.Services.AddSingleton<TiaSession>();

        builder.Services
            .AddMcpServer(options => options.ServerInstructions = ServerInstructions)
            .WithStdioServerTransport()
            .WithToolsFromAssembly(); // auto-discovers [McpServerToolType] classes in Tools/

        var app = builder.Build();
        await app.RunAsync();
    }
}
