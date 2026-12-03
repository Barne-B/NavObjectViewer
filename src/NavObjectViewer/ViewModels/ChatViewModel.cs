using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.AI;
using NavObjectViewer.Ai;
using NavObjectViewer.Core.Projects;

namespace NavObjectViewer.ViewModels;

public enum ChatItemKind
{
    User,
    Assistant,
    Tool,
    Error,
}

public sealed partial class ChatItemViewModel(ChatItemKind kind, string text) : ObservableObject
{
    public ChatItemKind Kind { get; } = kind;
    [ObservableProperty] private string _text = text;
}

/// <summary>
/// The assistant panel of a project window (merge or customize): AI state, the conversation and
/// the busy flag that other AI actions of the window (proposals, inline edits) share.
/// </summary>
public sealed partial class ChatViewModel : ObservableObject
{
    private readonly Workspace _workspace;
    private readonly Func<string?> _selection;
    private readonly string _logArea;
    private NavChatSession? _session;
    private CancellationTokenSource? _cts;

    public ChatViewModel(Workspace workspace, Func<string?> selection, string logArea)
    {
        _workspace = workspace;
        _selection = selection;
        _logArea = logArea;
    }

    public AiSettings Settings { get; private set; } = AiSettings.Load();

    public ObservableCollection<ChatItemViewModel> Items { get; } = [];

    /// <summary>Empty-state text: heading, explanation and example prompts.</summary>
    public string IntroTitle { get; init; } = "Ask the assistant";
    public string IntroText { get; init; } = string.Empty;
    public IReadOnlyList<string> Examples { get; init; } = [];
    public string Placeholder { get; init; } = "Ask about the selection…";

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private string _input = string.Empty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _status = string.Empty;
    [ObservableProperty] private string _blocker = string.Empty;
    [ObservableProperty] private bool _needsOptIn;

    /// <summary>Raised on the UI thread after a turn or another AI action ended (the AI may have changed things).</summary>
    public event Action? TurnCompleted;

    /// <summary>Why AI cannot be used right now ("" when it can).</summary>
    private string CurrentBlocker()
    {
        if (_workspace.Project is null)
            return "Open a project first.";
        if (!_workspace.Project.AiEnabled)
            return "Cloud AI is off for this project. Switching it on sends the code the AI reads (and your messages) to the provider.";
        if (SecretStore.Read(Settings.Provider) is not { Length: > 0 })
            return $"No API key for {Settings.Provider} yet — add it in the AI settings.";
        return string.Empty;
    }

    public void RefreshState()
    {
        Status = $"{Settings.Provider} · {Settings.Model}";
        Blocker = CurrentBlocker();
        NeedsOptIn = _workspace.Project is { AiEnabled: false };
    }

    /// <summary>True when AI can run; otherwise opens the panel so the blocker is visible.</summary>
    public bool EnsureReady()
    {
        RefreshState();
        if (Blocker.Length == 0)
            return true;
        IsOpen = true;
        return false;
    }

    public void ReloadSettings()
    {
        Settings = AiSettings.Load();
        _session = null; // new provider or key: start a fresh session
        RefreshState();
    }

    /// <summary>Another project was opened: a new conversation.</summary>
    public void StartOver()
    {
        _session = null;
        Items.Clear();
        RefreshState();
    }

    public IChatClient CreateClient() => AiClientFactory.Create(Settings, SecretStore.Read(Settings.Provider) ?? string.Empty);

    /// <summary>Mark the window's AI as busy for another action (proposal, inline edit); dispose to end.</summary>
    public CancellationTokenSource BeginWork()
    {
        IsBusy = true;
        _cts = new CancellationTokenSource();
        return _cts;
    }

    public void EndWork()
    {
        IsBusy = false;
        _cts?.Dispose();
        _cts = null;
        TurnCompleted?.Invoke();
    }

    [RelayCommand]
    private void EnableAiForProject()
    {
        if (_workspace.Project?.FilePath is null)
            return;
        _workspace.Project.AiEnabled = true;
        _workspace.Project.Save(_workspace.Project.FilePath);
        RefreshState();
    }

    partial void OnIsOpenChanged(bool value)
    {
        if (value)
            RefreshState();
    }

    [RelayCommand]
    private Task SendAsync() => SendTextAsync(Input.Trim());

    /// <summary>Send a message as if the user typed it (e.g. "Fix with AI").</summary>
    public async Task SendTextAsync(string text)
    {
        if (text.Length == 0 || IsBusy)
            return;
        IsOpen = true;
        if (!EnsureReady())
            return;

        Input = string.Empty;
        Items.Add(new ChatItemViewModel(ChatItemKind.User, text));
        ChatItemViewModel? answer = null;
        CancellationTokenSource cts = BeginWork();
        try
        {
            _session ??= new NavChatSession(CreateClient(), Settings, _workspace);
            await foreach (ChatEvent e in _session.SendAsync(text, _selection(), cts.Token))
            {
                switch (e)
                {
                    case ChatTextDelta d:
                        if (answer is null)
                            Items.Add(answer = new ChatItemViewModel(ChatItemKind.Assistant, string.Empty));
                        answer.Text += d.Text;
                        break;
                    case ChatToolCall call:
                        Items.Add(new ChatItemViewModel(ChatItemKind.Tool, ToolLabel(call)));
                        answer = null; // text after a tool call starts a new bubble
                        break;
                    case ChatToolResult { Failed: true } failed:
                        Items.Add(new ChatItemViewModel(ChatItemKind.Tool, $"↳ {failed.Tool} failed; the assistant sees why"));
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            Items.Add(new ChatItemViewModel(ChatItemKind.Error, "Stopped."));
        }
        catch (Exception ex)
        {
            Logging.Log(_logArea, ex);
            Items.Add(new ChatItemViewModel(ChatItemKind.Error, AiErrors.Friendly(ex, Settings.Provider)));
        }
        finally
        {
            EndWork();
        }
    }

    [RelayCommand]
    private void Stop() => _cts?.Cancel();

    [RelayCommand]
    private void Clear()
    {
        Items.Clear();
        _session?.Reset();
    }

    private static string ToolLabel(ChatToolCall call) => call.Tool switch
    {
        "get_merge_conflicts" => "Reading the conflicts · " + call.Summary,
        "get_object_text" or "get_procedure" or "get_object_outline" => "Reading code · " + call.Summary,
        "search_code" => "Searching · " + call.Summary,
        "propose_resolution" => "Proposing a resolution · " + call.Summary,
        "edit_object" or "replace_part" or "insert_part" => "Editing · " + call.Summary,
        "create_object" => "Creating an object · " + call.Summary,
        "get_changes" or "get_change" or "check_changes" => "Reviewing changes · " + call.Summary,
        "get_compile_errors" => "Reading compile errors",
        "get_free_ids" => "Looking for free numbers · " + call.Summary,
        _ => call.Summary,
    };
}
