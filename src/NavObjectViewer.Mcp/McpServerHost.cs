using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Protocol;
using NavObjectViewer.Core.Projects;

namespace NavObjectViewer.Mcp;

/// <summary>
/// Runs the stdio MCP server: <c>NavObjectViewer.exe --mcp [--project file.navmerge] [--open path[=alias]]...</c>.
/// Nothing but MCP messages may be written to stdout.
/// </summary>
public static class McpServerHost
{
    public const string Flag = "--mcp";

    private const string Instructions = """
        Tools over classic Dynamics NAV / Business Central 14 C/AL text exports (C/SIDE .txt).
        Start with list_sources; if nothing is open, use open_merge_project (aliases base/a/b) or open_export.
        Navigate cheaply: list_objects / compare_sources → get_object_outline → get_procedure or
        get_object_text with a part key chain. Avoid reading whole objects; reports carry large layout data.
        In a merge project, 'base' is the common ancestor (standard NAV), 'a' and 'b' are the two modified
        versions (e.g. add-on and customer database); the project goal says which side is merged into which.
        Exports are often partial and customer systems are usually reachable only by remote desktop:
        never guess the content of an object that is not in the sources. When the merge reports objects
        that need an export, call get_export_requests and ask the user to export exactly those objects
        (it gives the Object Designer filters), wait for the file path, then call add_export.
        There is usually no database to compile against: use check_import before handing a result over.
        For a conflict, read get_merge_conflicts and the surrounding code, then call propose_resolution:
        the app checks the proposal and the user accepts or rejects it; nothing is applied by you.
        All tools are read-only except add_export (adds a file to the project) and propose_resolution
        (stores a checked proposal in the project).
        """;

    public static bool IsRequested(string[] args) => args.Any(a => a.Equals(Flag, StringComparison.OrdinalIgnoreCase));

    public static async Task<int> RunAsync(string[] args, CancellationToken ct = default)
    {
        var workspace = new Workspace();
        try
        {
            PreOpen(workspace, args);
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"navobjectviewer: {ex.Message}");
            return 2;
        }

        HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { Args = args });
        builder.Services.AddSingleton(workspace);
        builder.Services
            .AddMcpServer(o =>
            {
                o.ServerInfo = new Implementation
                {
                    Name = "navobjectviewer",
                    Version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "1.0",
                };
                o.ServerInstructions = Instructions;
            })
            .WithStdioServerTransport()
            .WithTools<NavTools>();

        await builder.Build().RunAsync(ct);
        return 0;
    }

    private static void PreOpen(Workspace workspace, string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--project", StringComparison.OrdinalIgnoreCase))
                workspace.OpenProject(args[++i]);
            else if (args[i].Equals("--open", StringComparison.OrdinalIgnoreCase))
            {
                string spec = args[++i];
                int eq = spec.LastIndexOf('=');
                if (eq > 1)
                    workspace.Open(spec[..eq], spec[(eq + 1)..]);
                else
                    workspace.Open(spec);
            }
        }
    }
}
