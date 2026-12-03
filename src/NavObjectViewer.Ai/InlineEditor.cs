using System.ComponentModel;
using System.Text;
using Microsoft.Extensions.AI;
using NavObjectViewer.Core.Customize;
using NavObjectViewer.Core.Merge;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Projects;

namespace NavObjectViewer.Ai;

/// <summary>What the model answers for an inline edit.</summary>
public sealed class InlineEditAnswer
{
    [Description("The new text for exactly the selected lines (whole lines, export indentation, no line numbers). May be longer or shorter than the selection; empty deletes it.")]
    public string Replacement { get; set; } = string.Empty;

    [Description("One or two sentences for the developer: what was changed.")]
    public string Explanation { get; set; } = string.Empty;
}

/// <summary>The edited object, ready to show as a diff; nothing is stored until the user applies it.</summary>
public sealed record InlineEditResult(string NewText, string Replacement, string Explanation, ProposalCheckResult Check);

/// <summary>
/// Ctrl+K in the customize editor: the selected lines of one object and an instruction go to the
/// AI, which answers with the replacement lines. The result is checked like any change and sent
/// back once with the failed checks.
/// </summary>
public sealed class InlineEditor(IChatClient client, AiSettings settings)
{
    private const int MaxObjectChars = 60_000;
    private const int WindowLines = 120;

    public int MaxAttempts { get; init; } = 2;

    /// <param name="firstLine">First selected line, 0-based.</param>
    /// <param name="lastLine">Last selected line, 0-based, inclusive.</param>
    public async Task<InlineEditResult> EditAsync(Workspace workspace, NavObjectType type, int id, int firstLine, int lastLine,
        string instruction, CancellationToken ct = default)
    {
        ChangeSession session = workspace.Changes;
        string current = session.CurrentText(type, id);
        string[] lines = current.TrimEnd('\r', '\n').Split("\r\n");
        firstLine = Math.Clamp(firstLine, 0, lines.Length - 1);
        lastLine = Math.Clamp(lastLine, firstLine, lines.Length - 1);

        var messages = new List<ChatMessage>
        {
            AiPrompts.System(workspace.Project, null),
            new(ChatRole.User, Prompt(type, id, lines, firstLine, lastLine, instruction)),
        };
        ChatOptions options = AiClientFactory.Options(settings, "inline-edit", workspace.Project?.Name);
        options.ResponseFormat = ChatResponseFormat.ForJsonSchema<InlineEditAnswer>();

        InlineEditResult? last = null;
        for (int attempt = 0; attempt < MaxAttempts; attempt++)
        {
            ChatResponse response = await client.GetResponseAsync(messages, options, ct);
            messages.AddRange(response.Messages);
            InlineEditAnswer? answer = Parse(response.Text);
            if (answer is null)
            {
                messages.Add(new ChatMessage(ChatRole.User, "Answer with the JSON object only (replacement, explanation)."));
                continue;
            }

            string newText = Apply(lines, firstLine, lastLine, answer.Replacement);
            ProposalCheckResult check = session.Preview(type, id, newText);
            last = new InlineEditResult(newText, answer.Replacement, answer.Explanation.Trim(), check);
            if (check.IsValid)
                return last;
            messages.Add(new ChatMessage(ChatRole.User,
                "The edited object fails these checks. Fix the replacement and answer again with the JSON object.\n" + check.Format()));
        }
        return last ?? throw new InvalidOperationException("The AI did not return a usable edit.");
    }

    /// <summary>The object with lines first..last replaced (CRLF, one trailing line break).</summary>
    public static string Apply(string[] lines, int firstLine, int lastLine, string replacement)
    {
        string cleaned = TextEdits.StripLineNumbers(TextEdits.Crlf(replacement)).TrimEnd('\r', '\n');
        IEnumerable<string> middle = cleaned.Length == 0 ? [] : cleaned.Split("\r\n");
        return TextEdits.Normalize(string.Join("\r\n", lines.Take(firstLine).Concat(middle).Concat(lines.Skip(lastLine + 1))));
    }

    public static string Prompt(NavObjectType type, int id, string[] lines, int firstLine, int lastLine, string instruction)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Edit {type} {id} ({lines[0].Trim()}). Instruction from the developer:");
        sb.AppendLine(instruction.Trim());
        sb.AppendLine();

        bool whole = lines.Sum(l => l.Length + 2) <= MaxObjectChars;
        int from = whole ? 0 : Math.Max(0, firstLine - WindowLines);
        int to = whole ? lines.Length - 1 : Math.Min(lines.Length - 1, lastLine + WindowLines);
        sb.AppendLine(whole ? "=== The object (line numbers for reference only)" : $"=== Lines {from + 1}-{to + 1} of the object");
        for (int i = from; i <= to; i++)
        {
            string mark = i >= firstLine && i <= lastLine ? ">" : " ";
            sb.Append(mark).Append($"{i + 1,5}: ").AppendLine(lines[i]);
        }
        sb.AppendLine("=== end");
        if (!whole)
        {
            int codeVar = Array.FindIndex(lines, l => l == "  CODE");
            if (codeVar >= 0)
            {
                sb.AppendLine("=== Global variables");
                foreach (string l in lines.Skip(codeVar).TakeWhile(l => !l.TrimStart().StartsWith("PROCEDURE", StringComparison.Ordinal) && !l.Contains("BEGIN")).Take(200))
                    sb.AppendLine(l);
                sb.AppendLine("=== end");
            }
        }
        sb.AppendLine();
        sb.AppendLine($"The selected lines are marked with '>' (lines {firstLine + 1}-{lastLine + 1}). Answer with the text that replaces exactly these lines: "
                      + "whole lines, the same indentation, no line numbers. To insert, repeat the selected lines and add the new ones. "
                      + "A new variable cannot be declared in the replacement unless the selection covers the VAR block — then say so in the explanation. "
                      + "Use only fields, variables and functions that exist.");
        return sb.ToString();
    }

    public static InlineEditAnswer? Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        int start = text.IndexOf('{');
        int end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
            return null;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<InlineEditAnswer>(text[start..(end + 1)],
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
