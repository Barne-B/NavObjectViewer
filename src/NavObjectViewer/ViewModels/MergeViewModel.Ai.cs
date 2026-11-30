using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.AI;
using NavObjectViewer.Ai;
using NavObjectViewer.Core.Compare;
using NavObjectViewer.Core.Merge;
using NavObjectViewer.Core.Services;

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

/// <summary>The AI side of the merge window: chat panel and conflict proposals.</summary>
public partial class MergeViewModel
{
    private AiSettings _aiSettings = AiSettings.Load();
    private NavChatSession? _chat;
    private CancellationTokenSource? _aiCts;

    public ObservableCollection<ChatItemViewModel> ChatItems { get; } = [];

    [ObservableProperty] private bool _isChatOpen;
    [ObservableProperty] private string _chatInput = string.Empty;
    [ObservableProperty] private bool _isAiBusy;
    [ObservableProperty] private string _aiStatus = string.Empty;
    [ObservableProperty] private string _aiBlocker = string.Empty;
    [ObservableProperty] private bool _aiNeedsOptIn;

    [ObservableProperty] private bool _hasProposal;
    [ObservableProperty] private string _proposalHeader = string.Empty;
    [ObservableProperty] private string _proposalExplanation = string.Empty;
    [ObservableProperty] private string _proposalChecks = string.Empty;
    [ObservableProperty] private bool _isProposalValid;
    [ObservableProperty] private bool _showProposalDiff;

    /// <summary>Why AI cannot be used right now ("" when it can).</summary>
    private string Blocker()
    {
        if (_workspace.Project is null)
            return "Open a merge project first.";
        if (!_workspace.Project.AiEnabled)
            return "Cloud AI is off for this project. Switching it on sends conflict texts and the code the AI reads to the provider.";
        if (SecretStore.Read(_aiSettings.Provider) is not { Length: > 0 })
            return $"No API key for {_aiSettings.Provider} yet — add it in the AI settings.";
        return string.Empty;
    }

    public void RefreshAiState()
    {
        AiStatus = $"{_aiSettings.Provider} · {_aiSettings.Model}";
        AiBlocker = Blocker();
        AiNeedsOptIn = _workspace.Project is { AiEnabled: false };
    }

    public void ReloadAiSettings()
    {
        _aiSettings = AiSettings.Load();
        _chat = null; // new provider or key: start a fresh session
        RefreshAiState();
    }

    private IChatClient CreateClient()
        => AiClientFactory.Create(_aiSettings, SecretStore.Read(_aiSettings.Provider) ?? string.Empty);

    /// <summary>Switch cloud AI on for the open project and save that in the project file.</summary>
    [RelayCommand]
    private void EnableAiForProject()
    {
        if (_workspace.Project?.FilePath is null)
            return;
        _workspace.Project.AiEnabled = true;
        _workspace.Project.Save(_workspace.Project.FilePath);
        RefreshAiState();
    }

    partial void OnIsChatOpenChanged(bool value)
    {
        if (value)
            RefreshAiState();
    }

    // ---- chat -------------------------------------------------------------------

    [RelayCommand]
    private async Task SendChatAsync()
    {
        string text = ChatInput.Trim();
        if (text.Length == 0 || IsAiBusy)
            return;
        RefreshAiState();
        if (AiBlocker.Length > 0)
            return;

        ChatInput = string.Empty;
        ChatItems.Add(new ChatItemViewModel(ChatItemKind.User, text));
        ChatItemViewModel? answer = null;
        IsAiBusy = true;
        _aiCts = new CancellationTokenSource();
        try
        {
            _chat ??= new NavChatSession(CreateClient(), _aiSettings, _workspace);
            await foreach (ChatEvent e in _chat.SendAsync(text, SelectionContext(), _aiCts.Token))
            {
                switch (e)
                {
                    case ChatTextDelta d:
                        if (answer is null)
                            ChatItems.Add(answer = new ChatItemViewModel(ChatItemKind.Assistant, string.Empty));
                        answer.Text += d.Text;
                        break;
                    case ChatToolCall call:
                        ChatItems.Add(new ChatItemViewModel(ChatItemKind.Tool, ToolLabel(call)));
                        answer = null; // text after a tool call starts a new bubble
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            ChatItems.Add(new ChatItemViewModel(ChatItemKind.Error, "Stopped."));
        }
        catch (Exception ex)
        {
            Logging.Log("Merge.Chat", ex);
            ChatItems.Add(new ChatItemViewModel(ChatItemKind.Error, AiErrors.Friendly(ex, _aiSettings.Provider)));
        }
        finally
        {
            IsAiBusy = false;
            _aiCts.Dispose();
            _aiCts = null;
            AfterAiChange();
        }
    }

    [RelayCommand]
    private void StopAi() => _aiCts?.Cancel();

    [RelayCommand]
    private void ClearChat()
    {
        ChatItems.Clear();
        _chat?.Reset();
    }

    private static string ToolLabel(ChatToolCall call) => call.Tool switch
    {
        "get_merge_conflicts" => "Reading the conflicts · " + call.Summary,
        "get_object_text" or "get_procedure" or "get_object_outline" => "Reading code · " + call.Summary,
        "search_code" => "Searching · " + call.Summary,
        "propose_resolution" => "Proposing a resolution · " + call.Summary,
        _ => call.Summary,
    };

    /// <summary>What the user is looking at, so "this conflict" means something to the AI.</summary>
    private string? SelectionContext()
    {
        if (SelectedRow is null)
            return null;
        ObjectMerge om = SelectedRow.Model;
        var sb = new StringBuilder($"{om.Key} {om.Name} ({OutcomeText(om.Outcome)})");
        if (SelectedItem?.Conflict is { } c)
            sb.Append($", conflict #{om.Conflicts.IndexOf(c) + 1} {c.Kind} at {(c.Path.Length == 0 ? "object level" : c.Path)}");
        return sb.ToString();
    }

    // ---- proposals ----------------------------------------------------------------

    [RelayCommand]
    private async Task ProposeAsync()
    {
        if (_run is null || SelectedRow is null || SelectedItem?.Conflict is not { } conflict || IsAiBusy)
            return;
        RefreshAiState();
        if (AiBlocker.Length > 0)
        {
            IsChatOpen = true;
            return;
        }

        ObjectMerge om = SelectedRow.Model;
        IsAiBusy = true;
        StatusText = $"Asking {_aiSettings.Provider} for a proposal for {om.Key} {conflict.Path}…";
        _aiCts = new CancellationTokenSource();
        try
        {
            var proposer = new ConflictProposer(CreateClient(), _aiSettings);
            ConflictProposal p = await proposer.ProposeAsync(_run, om, conflict, _aiCts.Token);
            StatusText = p.Check!.IsValid
                ? $"Proposal ready ({p.Confidence:P0} confident) — review it and accept or reject."
                : "The AI's proposal failed the checks twice; it is shown for reference but cannot be accepted.";
            if (p.Check.IsValid && _workspace.Project?.FilePath is { } file)
                _workspace.Project.Save(file);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Proposal cancelled.";
        }
        catch (Exception ex)
        {
            Logging.Log("Merge.Propose", ex);
            StatusText = $"No proposal: {AiErrors.Friendly(ex, _aiSettings.Provider)}";
        }
        finally
        {
            IsAiBusy = false;
            _aiCts.Dispose();
            _aiCts = null;
            AfterAiChange();
        }
    }

    [RelayCommand]
    private void AcceptProposal()
    {
        if (_run is null || SelectedItem?.Conflict is not { Proposal: { Check.IsValid: true } p } conflict)
            return;
        ProjectMerger.DropProposal(_run, conflict);
        Resolve(p.Resolution);
        StatusText = $"Proposal accepted ({p.By}). Save decisions to keep it for reruns.";
    }

    [RelayCommand]
    private void RejectProposal()
    {
        if (_run is null || SelectedItem?.Conflict is not { } conflict)
            return;
        ProjectMerger.DropProposal(_run, conflict);
        if (_workspace.Project?.FilePath is { } file)
            _workspace.Project.Save(file);
        UpdateProposal();
    }

    /// <summary>Put the proposed text into the manual editor to adjust it before using it.</summary>
    [RelayCommand]
    private void EditProposal()
    {
        if (SelectedItem?.Conflict is not { Proposal: { } p } c)
            return;
        ResultText = p.Resolution.Kind switch
        {
            Resolution.Manual => p.Resolution.Text ?? string.Empty,
            Resolution.TakeTarget => c.TargetText ?? string.Empty,
            Resolution.TakeOther => c.OtherText ?? string.Empty,
            Resolution.OtherThenTarget => c.OtherThenTargetText ?? string.Empty,
            _ => c.TargetThenOtherText ?? c.TargetText ?? string.Empty,
        };
        ManualEditorRequested?.Invoke();
    }

    /// <summary>Raised when the manual editor should open (e.g. to edit a proposal).</summary>
    public event Action? ManualEditorRequested;

    partial void OnShowProposalDiffChanged(bool value) => ShowLowerDiff();

    /// <summary>Refresh the proposal card for the selected conflict.</summary>
    private void UpdateProposal()
    {
        ConflictProposal? p = SelectedItem?.Conflict?.Proposal;
        HasProposal = p is not null && SelectedItem?.Conflict is { IsResolved: false };
        if (!HasProposal || p is null)
        {
            ShowProposalDiff = false;
            return;
        }

        ProposalHeader = $"{Describe(p.Resolution)} · {p.Confidence:P0} confident · {p.By}";
        ProposalExplanation = p.Explanation;
        ProposalChecks = p.Check?.Format() ?? "Not checked.";
        IsProposalValid = p.Check?.IsValid == true;
        ShowLowerDiff();
    }

    private string Describe(ConflictResolution r) => r.Kind switch
    {
        Resolution.TakeTarget => $"Take {TargetLabel}",
        Resolution.TakeOther => $"Take {OtherLabel}",
        Resolution.TargetThenOther => "Target, then other",
        Resolution.OtherThenTarget => "Other, then target",
        Resolution.Delete => "Delete the part",
        Resolution.RenumberOther => $"Renumber other to {r.Text}",
        _ => "Merged text",
    };

    /// <summary>The lower view shows base → other, or target → proposal while the proposal diff is on.</summary>
    private void ShowLowerDiff()
    {
        if (_run is null || SelectedRow is null || SelectedItem?.Conflict is not { } c)
            return;
        if (ShowProposalDiff && c.Proposal is { } p)
        {
            ObjectMerge preview = ProjectMerger.Preview(_run, SelectedRow.Model, c.Hash, p.Resolution);
            string target = SelectedRow.Model.Result is null ? string.Empty : Encodings.Nav.GetString(SelectedRow.Model.Result);
            string proposed = preview.Result is null ? string.Empty : Encodings.Nav.GetString(preview.Result);
            LowerCaption = "Current result  →  with the AI proposal";
            LowerDiff = LineDiff.SideBySide(target.TrimEnd(), proposed.TrimEnd());
        }
        else
        {
            LowerCaption = $"Base  →  {OtherLabel} (other)";
            LowerDiff = LineDiff.SideBySide((c.BaseText ?? string.Empty).TrimEnd(), (c.OtherText ?? string.Empty).TrimEnd());
        }
    }

    /// <summary>The AI may have stored proposals (chat tool): refresh the selection.</summary>
    private void AfterAiChange()
    {
        Application.Current?.Dispatcher.Invoke(() =>
        {
            foreach (MergeRowViewModel r in _rows)
                r.Refresh();
            UpdateProposal();
        });
    }
}
