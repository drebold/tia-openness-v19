using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace TiaOpennessMcp;

public class Program
{
    // V21 split Siemens.Engineering.dll into modular assemblies (Base, Step7, ...) that are not
    // copied next to the exe (Private=false in the csproj), so they must be resolved at runtime.
    // Must be registered before any Openness type is touched.
    private const string OpennessDir = @"C:\Program Files\Siemens\Automation\Portal V21\PublicAPI\V21\net48";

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
            .AddMcpServer()
            .WithStdioServerTransport()
            .WithToolsFromAssembly(); // auto-discovers [McpServerToolType] classes in Tools/

        var app = builder.Build();
        await app.RunAsync();
    }
}
