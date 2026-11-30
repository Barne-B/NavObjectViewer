using NavObjectViewer.Mcp;

namespace NavObjectViewer;

/// <summary>
/// Entry point: the normal WPF app, or the headless MCP server with <c>--mcp</c>
/// (same exe, so MCP clients and users install one thing).
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (McpServerHost.IsRequested(args))
            return McpServerHost.RunAsync(args).GetAwaiter().GetResult();

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
