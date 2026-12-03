using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Server;
using NavObjectViewer.Core.Projects;
using NavObjectViewer.Mcp;

namespace NavObjectViewer.Ai;

/// <summary>What the chat panel shows while a turn runs.</summary>
public abstract record ChatEvent;

public sealed record ChatTextDelta(string Text) : ChatEvent;

/// <summary>The AI calls one of the tools (e.g. reads a procedure).</summary>
public sealed record ChatToolCall(string Tool, string Summary) : ChatEvent;

public sealed record ChatToolResult(string Tool, bool Failed) : ChatEvent;

/// <summary>
/// The in-app chat: the C/AL knowledge pack and the project context as system prompt, and the
/// same tools the MCP server offers (minus the ones the UI owns: opening projects, running the
/// merge, adding exports). The AI reads code itself and stores proposals through
/// propose_resolution; it never changes the result directly.
/// </summary>
public sealed class NavChatSession
{
    private static readonly string[] ReadTools =
        ["list_sources", "list_objects", "get_object_outline", "get_object_text", "get_procedure", "search_code"];

    /// <summary>MCP tools the chat may use in a merge project. Opening, merging and adding exports stay with the user.</summary>
    public static readonly string[] ChatTools =
    [
        .. ReadTools,
        "compare_sources", "diff_object", "list_merge_objects", "get_merge_conflicts", "get_export_requests",
        "check_import", "propose_resolution",
    ];

    /// <summary>MCP tools the chat may use in a customize project: reading and editing the change set (never revert).</summary>
    public static readonly string[] CustomizeChatTools =
        [.. ReadTools, .. NavTools.CustomizeTools.Where(t => t != "revert_change")];

    private readonly IChatClient _client;
    private readonly AiSettings _settings;
    private readonly Workspace _workspace;
    private readonly List<ChatMessage> _history = [];
    private readonly NavTools _navTools;

    public NavChatSession(IChatClient client, AiSettings settings, Workspace workspace)
    {
        _settings = settings;
        _workspace = workspace;
        _navTools = new NavTools(workspace) { Actor = "AI chat" };
        _client = new ChatClientBuilder(client)
            .UseFunctionInvocation(configure: f =>
            {
                f.IncludeDetailedErrors = true; // tool errors are written for the model ("no such procedure ...")
                f.MaximumIterationsPerRequest = 25;
            })
            .Build();
    }

    public IReadOnlyList<ChatMessage> History => _history;

    public void Reset() => _history.Clear();

    /// <summary>Send one user message; <paramref name="context"/> describes what is selected in the window.</summary>
    public async IAsyncEnumerable<ChatEvent> SendAsync(string text, string? context, [EnumeratorCancellation] CancellationToken ct = default)
    {
        bool customize = _workspace.Project is { Kind: ProjectKind.Customize };
        string content = string.IsNullOrWhiteSpace(context) ? text : $"[Selected in the {(customize ? "customize" : "merge")} window: {context}]\n\n{text}";
        var user = new ChatMessage(ChatRole.User, content);

        // The system message is rebuilt each turn so the project summary is current; the cached
        // knowledge pack in front of it stays identical.
        var request = new List<ChatMessage> { AiPrompts.System(_workspace.Project, _workspace.LastMerge) };
        request.AddRange(_history);
        request.Add(user);

        ChatOptions options = AiClientFactory.Options(_settings, "chat", _workspace.Project?.Name);
        options.Tools = CreateTools(_navTools, customize ? CustomizeChatTools : ChatTools);

        var updates = new List<ChatResponseUpdate>();
        var callNames = new Dictionary<string, string>();
        await foreach (ChatResponseUpdate update in _client.GetStreamingResponseAsync(request, options, ct))
        {
            updates.Add(update);
            foreach (AIContent c in update.Contents)
            {
                switch (c)
                {
                    case TextContent t when !string.IsNullOrEmpty(t.Text):
                        yield return new ChatTextDelta(t.Text);
                        break;
                    case FunctionCallContent call:
                        callNames[call.CallId] = call.Name;
                        yield return new ChatToolCall(call.Name, Summarize(call));
                        break;
                    case FunctionResultContent result:
                        yield return new ChatToolResult(callNames.GetValueOrDefault(result.CallId, result.CallId), result.Exception is not null);
                        break;
                }
            }
        }

        _history.Add(user);
        _history.AddRange(updates.ToChatResponse().Messages);
    }

    public static IList<AITool> CreateTools(NavTools tools) => CreateTools(tools, ChatTools);

    public static IList<AITool> CreateTools(NavTools tools, IReadOnlyCollection<string> names)
    {
        var list = new List<AITool>();
        foreach (MethodInfo m in typeof(NavTools).GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (m.GetCustomAttribute<McpServerToolAttribute>() is not { Name: { } name } || !names.Contains(name))
                continue;
            list.Add(AIFunctionFactory.Create(m, tools, new AIFunctionFactoryOptions { Name = name }));
        }
        return list;
    }

    private static string Summarize(FunctionCallContent call)
    {
        if (call.Arguments is null || call.Arguments.Count == 0)
            return call.Name;
        IEnumerable<string> args = call.Arguments
            .Where(a => a.Key is not ("text" or "explanation") && a.Value is not null)
            .Select(a => $"{a.Key}={Short(a.Value)}");
        return $"{call.Name}({string.Join(", ", args)})";
    }

    private static string Short(object? value)
    {
        string s = value is JsonElement e ? e.ToString() : value?.ToString() ?? "";
        return s.Length > 40 ? s[..40] + "…" : s;
    }
}
