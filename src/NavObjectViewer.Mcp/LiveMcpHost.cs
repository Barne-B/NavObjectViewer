using System.IO.Pipes;
using System.Reflection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NavObjectViewer.Core.Projects;

namespace NavObjectViewer.Mcp;

/// <summary>
/// MCP server inside the running app: clients started with <c>--mcp</c> connect through a named
/// pipe (current user only) and work on the project of the active window, so their changes and
/// proposals appear in the app at once.
/// </summary>
public sealed class LiveMcpHost : IAsyncDisposable
{
    private readonly Func<Workspace?> _workspace;
    private readonly Mutex _owner;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _accept;
    private int _clients;

    /// <summary>One pipe per user and Windows session.</summary>
    public static string PipeName => $"NavObjectViewer.Mcp.{Environment.UserName}.{System.Diagnostics.Process.GetCurrentProcess().SessionId}";

    private LiveMcpHost(Func<Workspace?> workspace, Mutex owner)
    {
        _workspace = workspace;
        _owner = owner;
        _accept = Task.Run(AcceptLoop);
    }

    /// <summary>Number of attached clients; raised on a thread-pool thread.</summary>
    public event Action<int>? ClientsChanged;

    /// <summary>A client session ended with an unexpected error (for the app's log).</summary>
    public event Action<Exception>? Failed;

    public int Clients => Volatile.Read(ref _clients);

    /// <summary>Start hosting; null when another instance of the app already hosts the pipe.</summary>
    public static LiveMcpHost? TryStart(Func<Workspace?> workspace)
    {
        var owner = new Mutex(initiallyOwned: true, $"Local\\{PipeName}", out bool created);
        if (created)
            return new LiveMcpHost(workspace, owner);
        owner.Dispose();
        return null;
    }

    private async Task AcceptLoop()
    {
        CancellationToken ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (IOException)
            {
                await Task.Delay(1000, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                continue;
            }
            _ = Task.Run(() => ServeAsync(pipe, ct), CancellationToken.None);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        ClientsChanged?.Invoke(Interlocked.Increment(ref _clients));
        try
        {
            var tools = new NavTools(() => _workspace()
                ?? throw new McpException("No project window is open in NavObjectViewer. Ask the user to open a merge or customize project."));
            await using var transport = new StreamServerTransport(pipe, pipe, "navobjectviewer");
            await using McpServer server = McpServer.Create(transport, CreateOptions(tools, attached: true));
            await server.RunAsync(ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // client went away or the app closes
        }
        catch (Exception ex)
        {
            Failed?.Invoke(ex);
        }
        finally
        {
            await pipe.DisposeAsync();
            ClientsChanged?.Invoke(Interlocked.Decrement(ref _clients));
        }
    }

    /// <summary>Server options with every <see cref="NavTools"/> tool bound to <paramref name="tools"/>.</summary>
    public static McpServerOptions CreateOptions(NavTools tools, bool attached)
    {
        var collection = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (MethodInfo m in typeof(NavTools).GetMethods(BindingFlags.Public | BindingFlags.Instance))
            if (m.GetCustomAttribute<McpServerToolAttribute>() is not null)
                collection.Add(McpServerTool.Create(m, tools));
        return new McpServerOptions
        {
            ServerInfo = new Implementation
            {
                Name = "navobjectviewer",
                Version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "1.0",
            },
            ServerInstructions = McpServerHost.Instructions + (attached ? McpServerHost.AttachedInstructions : string.Empty),
            ToolCollection = collection,
        };
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        await _accept.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try
        {
            _owner.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // released by another thread's exit
        }
        _owner.Dispose();
        _cts.Dispose();
    }
}
