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

/// <summary>The AI side of the merge window: the assistant panel and conflict proposals.</summary>
public partial class MergeViewModel
{
    private ChatViewModel? _chatVm;

    /// <summary>The assistant panel.</summary>
    public ChatViewModel Chat => _chatVm ??= CreateChat();

    [ObservableProperty] private bool _hasProposal;
    [ObservableProperty] private string _proposalHeader = string.Empty;
    [ObservableProperty] private string _proposalExplanation = string.Empty;
    [ObservableProperty] private string _proposalChecks = string.Empty;
    [ObservableProperty] private bool _isProposalValid;
    [ObservableProperty] private bool _showProposalDiff;

    private ChatViewModel CreateChat()
    {
        var chat = new ChatViewModel(_workspace, SelectionContext, "Merge.Chat")
        {
            IntroTitle = "Ask about the merge",
            IntroText = "The assistant knows C/AL, the project goal and the merge result, and reads the exports itself. It can store proposals; you accept them.",
            Examples =
            [
                "Explain what both sides changed in this conflict",
                "Propose resolutions for all conflicts of this object",
                "Which objects still need an export, and why?",
            ],
            Placeholder = "Ask about the selected object or conflict…",
        };
        chat.TurnCompleted += AfterAiChange;
        return chat;
    }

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
        if (_run is null || SelectedRow is null || SelectedItem?.Conflict is not { } conflict || Chat.IsBusy)
            return;
        if (!Chat.EnsureReady())
            return;

        ObjectMerge om = SelectedRow.Model;
        StatusText = $"Asking {Chat.Settings.Provider} for a proposal for {om.Key} {conflict.Path}…";
        CancellationTokenSource cts = Chat.BeginWork();
        try
        {
            var proposer = new ConflictProposer(Chat.CreateClient(), Chat.Settings);
            ConflictProposal p = await proposer.ProposeAsync(_run, om, conflict, cts.Token);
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
            StatusText = $"No proposal: {AiErrors.Friendly(ex, Chat.Settings.Provider)}";
        }
        finally
        {
            Chat.EndWork();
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
