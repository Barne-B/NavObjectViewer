using System.IO.Pipes;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Protocol;
using NavObjectViewer.Core.Projects;

namespace NavObjectViewer.Mcp;

/// <summary>
/// Runs the stdio MCP server: <c>NavObjectViewer.exe --mcp [--attach | --no-attach] [--project file.navmerge] [--open path[=alias]]...</c>.
/// When the app is running (and no --project/--open is given), the client is attached to it: stdin/stdout
/// are relayed to the app's pipe and the tools work on the active window's project. Otherwise a
/// standalone server with its own workspace runs. Nothing but MCP messages may be written to stdout.
/// </summary>
public static class McpServerHost
{
    public const string Flag = "--mcp";

    public const string Instructions = """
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
        Customize projects (smaller customizations of one database): 'b' is the database export and 'work'
        is 'b' with all changes applied. Read with get_object_outline / get_procedure / get_object_text on
        'work', change with edit_object (exact text), replace_part / insert_part (key chains from the
        outline) or create_object (number from get_free_ids). Every edit is checked at once (fields,
        variables, functions, BEGIN/END, CP850) — fix failed checks before you stop. Never invent fields or
        objects: when an object you need is in no export, ask the user to export it. Mark changed lines with
        the project's modification marker if it has one. The user accepts changes and compiles; compile
        errors come back through get_compile_errors.
        Read-only except add_export (adds a file to the project), propose_resolution (stores a checked
        proposal) and the customize edit tools (they change only the project's change set).
        """;

    /// <summary>Added when the client is attached to the running app.</summary>
    public const string AttachedInstructions = """

        You are attached to the running NavObjectViewer app: you work on the project of the user's active
        window, and the user sees your proposals and changes there as you make them. Opening projects,
        running the merge and adding exports are done by the user in the app.
        """;

    public static bool IsRequested(string[] args) => args.Any(a => a.Equals(Flag, StringComparison.OrdinalIgnoreCase));

    public static async Task<int> RunAsync(string[] args, CancellationToken ct = default)
    {
        bool explicitSources = args.Any(a => a.Equals("--project", StringComparison.OrdinalIgnoreCase) || a.Equals("--open", StringComparison.OrdinalIgnoreCase));
        bool forceAttach = args.Any(a => a.Equals("--attach", StringComparison.OrdinalIgnoreCase));
        bool noAttach = args.Any(a => a.Equals("--no-attach", StringComparison.OrdinalIgnoreCase));
        if (forceAttach || (!noAttach && !explicitSources))
        {
            int? relayed = await TryRelayAsync(forceAttach ? 5000 : 300, ct);
            if (relayed is { } code)
                return code;
            if (forceAttach)
            {
                await Console.Error.WriteLineAsync("navobjectviewer: the app is not running (--attach).");
                return 3;
            }
        }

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

    /// <summary>Relay stdin/stdout to the running app's pipe; null when no app is listening.</summary>
    private static async Task<int?> TryRelayAsync(int timeoutMs, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", LiveMcpHost.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(timeoutMs, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            await pipe.DisposeAsync();
            return null;
        }

        await using (pipe)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await using Stream stdin = Console.OpenStandardInput();
            await using Stream stdout = Console.OpenStandardOutput();
            Task up = stdin.CopyToAsync(pipe, cts.Token);
            Task down = pipe.CopyToAsync(stdout, cts.Token);
            await Task.WhenAny(up, down);
            await cts.CancelAsync();
            return 0;
        }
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
