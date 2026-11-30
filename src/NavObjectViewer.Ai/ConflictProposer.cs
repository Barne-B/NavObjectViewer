using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using NavObjectViewer.Core.Merge;
using NavObjectViewer.Core.Model;

namespace NavObjectViewer.Ai;

/// <summary>What the model answers for a conflict.</summary>
public sealed class ProposalAnswer
{
    [Description("TakeTarget, TakeOther, TargetThenOther, OtherThenTarget, Delete, Manual or RenumberOther.")]
    public string Resolution { get; set; } = string.Empty;

    [Description("Manual: the complete merged text of the part, in export format with the original indentation. RenumberOther: the new number. Otherwise empty.")]
    public string Text { get; set; } = string.Empty;

    [Description("Short explanation for the developer: what each side changed and why this resolution keeps both intents.")]
    public string Explanation { get; set; } = string.Empty;

    [Description("0 to 1: how sure you are.")]
    public double Confidence { get; set; }
}

/// <summary>
/// Asks the AI for a resolution of one conflict and runs <see cref="ProposalCheck"/> on it. A
/// rejected proposal is sent back once with the failed checks. Nothing is applied: the result is
/// attached to the conflict for a person to accept.
/// </summary>
public sealed partial class ConflictProposer(IChatClient client, AiSettings settings)
{
    private const int MaxPartChars = 60_000;

    public int MaxAttempts { get; init; } = 2;

    public async Task<ConflictProposal> ProposeAsync(MergeRun run, ObjectMerge om, MergeConflict conflict, CancellationToken ct = default)
    {
        var messages = new List<ChatMessage>
        {
            AiPrompts.System(run.Project, run),
            new(ChatRole.User, ConflictPrompt(run, om, conflict)),
        };
        ChatOptions options = AiClientFactory.Options(settings, "proposal", run.Project.Name);
        options.ResponseFormat = ChatResponseFormat.ForJsonSchema<ProposalAnswer>();

        ConflictProposal? last = null;
        for (int attempt = 0; attempt < MaxAttempts; attempt++)
        {
            ChatResponse response = await client.GetResponseAsync(messages, options, ct);
            messages.AddRange(response.Messages);

            ProposalAnswer? answer = Parse(response.Text);
            if (answer is null || !Enum.TryParse(answer.Resolution, true, out Resolution kind) || kind == Resolution.Unresolved)
            {
                messages.Add(new ChatMessage(ChatRole.User, "Answer with the JSON object only (resolution, text, explanation, confidence)."));
                continue;
            }

            var proposal = new ConflictProposal(
                conflict.Hash,
                new ConflictResolution(kind, answer.Text.Length > 0 ? NormalizeLineEndings(answer.Text, conflict) : null),
                answer.Explanation.Trim(),
                Math.Clamp(answer.Confidence, 0, 1),
                $"{settings.Provider} {settings.Model}",
                DateTime.Now);
            last = ProjectMerger.Propose(run, om, conflict, proposal);
            if (last.Check!.IsValid)
                return last;

            messages.Add(new ChatMessage(ChatRole.User,
                "The proposal was rejected by the checks below. Fix it and answer again with the JSON object.\n" + last.Check.Format()));
        }

        return last ?? throw new InvalidOperationException("The AI did not return a usable proposal.");
    }

    public static string ConflictPrompt(MergeRun run, ObjectMerge om, MergeConflict c)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Propose a resolution for this conflict in {om.Key} {om.Name}.");
        sb.AppendLine($"Kind: {c.Kind}. Part: {(c.Path.Length == 0 ? "the whole object" : c.Path)}."
                      + (c.HunkCount > 1 ? $" {c.HunkCount} conflicting hunks inside the part." : ""));
        sb.AppendLine($"Target = {run.TargetSide} (the result goes into this database), other = {run.OtherSide} (its changes are brought in).");
        sb.AppendLine(c.Kind switch
        {
            ConflictKind.BothChanged => "Both sides changed this part differently since the base.",
            ConflictKind.ModifyDelete => "One side deleted this part, the other changed it.",
            ConflictKind.BothInserted => "Both sides added an element with the same number but different content; RenumberOther keeps both.",
            _ => "Both sides added an object with the same type and id; RenumberOther keeps both.",
        });
        sb.AppendLine();
        Part(sb, "BASE", c.BaseText);
        Part(sb, $"TARGET ({run.TargetSide})", c.TargetText);
        Part(sb, $"OTHER ({run.OtherSide})", c.OtherText);
        if (c.TargetThenOtherText is not null)
            Part(sb, "Deterministic candidate: non-conflicting changes merged, conflicting hunks as target lines then other lines", c.TargetThenOtherText);

        if (c.Path.StartsWith("CODE", StringComparison.Ordinal) && om.Target is not null)
        {
            CalObject target = run.Target.Parse(om.Target);
            if (target.Find("CODE", "VAR") is { } vars)
                Part(sb, $"Global variables of {run.TargetSide}", target.GetText(vars));
        }

        int? free = ProjectMerger.SuggestNumber(run, om, c);
        if (free is not null)
            sb.AppendLine($"A free number for RenumberOther: {free}.");
        sb.AppendLine();
        sb.AppendLine("Rules: Manual text replaces the whole part exactly as shown above (same first line, same indentation, same export format). "
                      + "Use only names that occur in one of the versions. Keep both sides' changes unless they exclude each other. "
                      + "Prefer TargetThenOther / OtherThenTarget when the candidate is already right.");
        return sb.ToString();
    }

    private static void Part(StringBuilder sb, string title, string? text)
    {
        sb.AppendLine($"=== {title}");
        if (text is null)
            sb.AppendLine("(not present)");
        else if (text.Length > MaxPartChars)
            sb.AppendLine(text[..MaxPartChars]).AppendLine($"[truncated, {text.Length:N0} chars in total]");
        else
            sb.AppendLine(text.TrimEnd());
        sb.AppendLine("=== end");
    }

    [GeneratedRegex(@"\{[\s\S]*\}")]
    private static partial Regex JsonObject();

    public static ProposalAnswer? Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        Match m = JsonObject().Match(text);
        if (!m.Success)
            return null;
        try
        {
            return JsonSerializer.Deserialize<ProposalAnswer>(m.Value, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Models answer with \n; the part texts of an export use \r\n.</summary>
    private static string NormalizeLineEndings(string text, MergeConflict c)
    {
        string sample = c.TargetText ?? c.OtherText ?? c.BaseText ?? string.Empty;
        string unified = text.Replace("\r\n", "\n");
        unified = sample.Contains("\r\n") ? unified.Replace("\n", "\r\n") : unified;
        // Part texts end with a line break; keep that so the next part starts on its own line.
        string nl = sample.Contains("\r\n") ? "\r\n" : "\n";
        return sample.EndsWith('\n') && !unified.EndsWith('\n') ? unified + nl : unified;
    }
}
