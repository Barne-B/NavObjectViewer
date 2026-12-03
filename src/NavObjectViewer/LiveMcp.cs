using System.Windows;
using NavObjectViewer.Core.Projects;
using NavObjectViewer.Mcp;

namespace NavObjectViewer;

/// <summary>
/// The app's live MCP endpoint: clients started with <c>--mcp</c> attach to the project window
/// the user activated last. Windows register their workspace here.
/// </summary>
public static class LiveMcp
{
    private static readonly List<(Window Window, Workspace Workspace)> Windows = [];
    private static LiveMcpHost? _host;
    private static Workspace? _active;

    /// <summary>Raised on the UI thread when clients attach or detach, or another window becomes active.</summary>
    public static event Action? Changed;

    public static int Clients => _host?.Clients ?? 0;

    public static bool IsHosting => _host is not null;

    public static Workspace? Active => _active;

    public static void Start()
    {
        _host = LiveMcpHost.TryStart(() => Application.Current?.Dispatcher.Invoke(() => _active));
        if (_host is null)
            return; // another instance of the app hosts the pipe
        _host.ClientsChanged += _ => Application.Current?.Dispatcher.BeginInvoke(() => Changed?.Invoke());
        _host.Failed += ex => Logging.Log("LiveMcp", ex);
    }

    public static async Task StopAsync()
    {
        if (_host is not null)
            await _host.DisposeAsync();
        _host = null;
    }

    /// <summary>Make the window's workspace the one attached clients work on while it is the last active project window.</summary>
    public static void Register(Window window, Workspace workspace)
    {
        workspace.OwnedByApp = true;
        Windows.Add((window, workspace));
        _active = workspace;
        window.Activated += (_, _) =>
        {
            if (_active == workspace)
                return;
            _active = workspace;
            Changed?.Invoke();
        };
        window.Closed += (_, _) =>
        {
            Windows.RemoveAll(w => w.Window == window);
            if (_active == workspace)
                _active = Windows.Count > 0 ? Windows[^1].Workspace : null;
            Changed?.Invoke();
        };
        Changed?.Invoke();
    }
}
