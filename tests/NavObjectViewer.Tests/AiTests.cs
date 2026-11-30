using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using NavObjectViewer.Ai;
using NavObjectViewer.Core.Merge;
using NavObjectViewer.Core.Model;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Projects;
using NavObjectViewer.Core.Services;
using NavObjectViewer.Mcp;
using Xunit;

namespace NavObjectViewer.Tests;

/// <summary>A scripted chat client: each call returns the next response and records the request.</summary>
internal sealed class FakeChatClient(params Func<IList<ChatMessage>, ChatOptions?, ChatResponse>[] script) : IChatClient
{
    private int _next;
    public List<(List<ChatMessage> Messages, ChatOptions? Options)> Requests { get; } = [];

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        Requests.Add((list, options));
        return Task.FromResult(script[Math.Min(_next++, script.Length - 1)](list, options));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ChatResponse r = await GetResponseAsync(messages, options, cancellationToken);
        foreach (ChatResponseUpdate u in r.ToChatResponseUpdates())
            yield return u;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }

    public static ChatResponse Text(string text, long input = 100, long output = 20)
        => new(new ChatMessage(ChatRole.Assistant, text)) { Usage = new UsageDetails { InputTokenCount = input, OutputTokenCount = output } };

    public static ChatResponse Answer(string resolution, string text, string explanation = "keeps both", double confidence = 0.8)
        => Text(JsonSerializer.Serialize(new { resolution, text, explanation, confidence }));
}

public sealed class AiTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "navai-" + Guid.NewGuid().ToString("N"));

    public AiTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string Codeunit(string line2, string version = "NAVW19.00") => string.Join("\r\n",
        "OBJECT Codeunit 50 Test",
        "{",
        "  OBJECT-PROPERTIES",
        "  {",
        $"    Version List={version};",
        "  }",
        "  PROPERTIES",
        "  {",
        "  }",
        "  CODE",
        "  {",
        "    VAR",
        "      Cust@1000 : Record 18;",
        "",
        "    PROCEDURE Run@1();",
        "    BEGIN",
        "      Line1;",
        $"      {line2}",
        "      Line3;",
        "    END;",
        "",
        "    BEGIN",
        "    END.",
        "  }",
        "}",
        "",
        "");

    /// <summary>Base, add-on (A) and customer (B) change the same line: one BothChanged conflict in CODE/Run@1.</summary>
    private Workspace Conflicting(Action<MergeProject>? configure = null)
    {
        File.WriteAllBytes(Path.Combine(_dir, "base.txt"), Encodings.Nav.GetBytes(Codeunit("Line2;")));
        File.WriteAllBytes(Path.Combine(_dir, "a.txt"), Encodings.Nav.GetBytes(Codeunit("AddonCode;", "NAVW19.00,CDO5.00")));
        File.WriteAllBytes(Path.Combine(_dir, "b.txt"), Encodings.Nav.GetBytes(Codeunit("CustomerCode;", "NAVW19.00,BRR")));
        var p = new MergeProject
        {
            Name = "AI test",
            Goal = "Bring the CDO add-on into the customer database.",
            Sources =
            [
                new ProjectSource { Role = SourceRole.Base, Path = "base.txt", Complete = true },
                new ProjectSource { Role = SourceRole.A, Path = "a.txt", Complete = true },
                new ProjectSource { Role = SourceRole.B, Path = "b.txt", Complete = true },
            ],
        };
        configure?.Invoke(p);
        string file = Path.Combine(_dir, "p.navmerge");
        p.Save(file);
        var ws = new Workspace();
        ws.OpenProject(file);
        ws.LastMerge = ProjectMerger.Run(ws);
        return ws;
    }

    private static (MergeRun Run, ObjectMerge Om, MergeConflict C) TheConflict(Workspace ws)
    {
        MergeRun run = ws.LastMerge!;
        ObjectMerge om = run.Find(NavObjectType.Codeunit, 50)!;
        return (run, om, Assert.Single(om.Conflicts));
    }

    private static string Both(MergeConflict c) => c.TargetText!.Replace("CustomerCode;", "CustomerCode;\r\n      AddonCode;");

    // ---- ProposalCheck ----------------------------------------------------------

    [Fact]
    public void Proposal_that_keeps_both_changes_passes_all_checks()
    {
        (MergeRun run, ObjectMerge om, MergeConflict c) = TheConflict(Conflicting());
        Assert.Equal("CODE/Run@1", c.Path);

        ProposalCheckResult check = ProposalCheck.Run(run, om, c, new ConflictResolution(Resolution.Manual, Both(c)));

        Assert.True(check.IsValid, check.Format());
        Assert.Empty(check.Items);
        Assert.Null(c.Resolution); // checking never applies anything
        Assert.Equal(MergeOutcome.Conflict, om.Outcome);
    }

    [Fact]
    public void Invented_names_are_rejected()
    {
        (MergeRun run, ObjectMerge om, MergeConflict c) = TheConflict(Conflicting());
        string text = Both(c).Replace("AddonCode;", "AddonCode;\r\n      SalesPostHelper.PostAll(Cust);");

        ProposalCheckResult check = ProposalCheck.Run(run, om, c, new ConflictResolution(Resolution.Manual, text));

        Assert.False(check.IsValid);
        CheckItem error = Assert.Single(check.Errors);
        Assert.Contains("SalesPostHelper", error.Message);
        Assert.Contains("PostAll", error.Message);
        Assert.DoesNotContain("Cust,", error.Message);
    }

    [Fact]
    public void Strings_and_comments_may_contain_any_words()
    {
        (MergeRun run, ObjectMerge om, MergeConflict c) = TheConflict(Conflicting());
        string text = Both(c).Replace("AddonCode;", "AddonCode; // merged by NewTool\r\n      MESSAGE('Hello Welt');");

        Assert.True(ProposalCheck.Run(run, om, c, new ConflictResolution(Resolution.Manual, text)).IsValid);
    }

    [Fact]
    public void Unbalanced_blocks_and_unknown_objects_are_rejected()
    {
        (MergeRun run, ObjectMerge om, MergeConflict c) = TheConflict(Conflicting());

        string unbalanced = Both(c).Replace("AddonCode;", "IF Cust.FINDFIRST THEN BEGIN\r\n        AddonCode;");
        ProposalCheckResult check = ProposalCheck.Run(run, om, c, new ConflictResolution(Resolution.Manual, unbalanced));
        Assert.Contains(check.Errors, e => e.Message.Contains("BEGIN/CASE and END do not balance"));

        string unknownObject = Both(c).Replace("AddonCode;", "AddonCode;\r\n      CODEUNIT.RUN(Codeunit 4711);");
        check = ProposalCheck.Run(run, om, c, new ConflictResolution(Resolution.Manual, unknownObject));
        Assert.Contains(check.Errors, e => e.Message.Contains("Codeunit 4711"));
    }

    [Fact]
    public void Characters_cp850_cannot_store_are_rejected()
    {
        (MergeRun run, ObjectMerge om, MergeConflict c) = TheConflict(Conflicting());
        string text = Both(c).Replace("AddonCode;", "AddonCode; // 5 €");

        ProposalCheckResult check = ProposalCheck.Run(run, om, c, new ConflictResolution(Resolution.Manual, text));

        Assert.Contains(check.Errors, e => e.Message.Contains("CP850"));
    }

    [Fact]
    public void Duplicate_declarations_are_found_but_dotnet_event_headers_are_not_declarations()
    {
        Assert.Equal(["RunStdNAVMail", "\">>CDO\""], ProposalCheck.Duplicates(
            "VAR\r\n  RunStdNAVMail@1005 : Boolean;\r\n  \">>CDO\"@1000 : Integer;\r\n  RunStdNAVMail@1160040000 : Boolean;\r\n  \">>CDO\"@1160040001 : Integer;"));
        Assert.Equal(["@1000 (Other)"], ProposalCheck.Duplicates("PROCEDURE X@1(A@1000 : Integer);\r\nVAR\r\n  Other@1000 : Integer;"));
        Assert.Empty(ProposalCheck.Duplicates("EVENT CameraProvider@1000::PictureAvailable@10(PictureName@1000 : Text;PictureFilePath@1001 : Text);"));
    }

    [Fact]
    public void Dropping_a_sides_change_is_a_warning()
    {
        (MergeRun run, ObjectMerge om, MergeConflict c) = TheConflict(Conflicting());

        ProposalCheckResult check = ProposalCheck.Run(run, om, c, new ConflictResolution(Resolution.Manual, c.TargetText));

        Assert.True(check.IsValid);
        Assert.Contains(check.Items, i => i.Severity == CheckSeverity.Warning && i.Message.Contains("other side added"));
    }

    [Fact]
    public void Text_that_breaks_the_object_structure_is_rejected()
    {
        (MergeRun run, ObjectMerge om, MergeConflict c) = TheConflict(Conflicting());

        ProposalCheckResult check = ProposalCheck.Run(run, om, c, new ConflictResolution(Resolution.Manual, "  }\r\n}\r\nAddonCode;\r\n"));

        Assert.False(check.IsValid);
    }

    [Fact]
    public void Proposals_are_stored_in_the_project_and_attached_again_on_rerun()
    {
        Workspace ws = Conflicting();
        (MergeRun run, ObjectMerge om, MergeConflict c) = TheConflict(ws);
        var proposal = new ConflictProposal(c.Hash, new ConflictResolution(Resolution.Manual, Both(c)), "keeps both", 0.9, "test", DateTime.Now);

        ConflictProposal stored = ProjectMerger.Propose(run, om, c, proposal);
        ws.Project!.Save(ws.Project.FilePath!);

        Assert.True(stored.Check!.IsValid);
        Assert.Same(stored, c.Proposal);
        ProposalRecord record = Assert.Single(MergeProject.Load(ws.Project.FilePath!).Proposals);
        Assert.Equal("Manual", record.Resolution);

        var again = new Workspace();
        again.OpenProject(ws.Project.FilePath!);
        MergeConflict rerun = Assert.Single(ProjectMerger.Run(again).Find(NavObjectType.Codeunit, 50)!.Conflicts);
        Assert.NotNull(rerun.Proposal);
        Assert.True(rerun.Proposal!.Check!.IsValid);
        Assert.Equal(Resolution.Manual, rerun.Proposal.Resolution.Kind);
        Assert.Null(rerun.Resolution); // still needs a person

        ProjectMerger.DropProposal(run, c);
        Assert.Empty(ws.Project.Proposals);
    }

    // ---- ConflictProposer ---------------------------------------------------------

    [Fact]
    public async Task Proposer_sends_failed_checks_back_once_and_returns_the_fixed_proposal()
    {
        (MergeRun run, ObjectMerge om, MergeConflict c) = TheConflict(Conflicting());
        string bad = Both(c).Replace("AddonCode;", "AddonCode;\r\n      InventedCall;").Replace("\r\n", "\n");
        var client = new FakeChatClient(
            (_, _) => FakeChatClient.Answer("Manual", bad),
            (_, _) => FakeChatClient.Answer("Manual", Both(c).Replace("\r\n", "\n"), "Customer line first, then the add-on hook.", 0.85));

        ConflictProposal p = await new ConflictProposer(client, new AiSettings()).ProposeAsync(run, om, c);

        Assert.Equal(2, client.Requests.Count);
        Assert.Contains("InventedCall", client.Requests[1].Messages.Last().Text);
        Assert.True(p.Check!.IsValid, p.Check.Format());
        Assert.Equal(Resolution.Manual, p.Resolution.Kind);
        Assert.Contains("\r\n      AddonCode;\r\n", p.Resolution.Text); // line endings follow the export
        Assert.Equal(0.85, p.Confidence);
        Assert.Equal("Claude claude-opus-5-5", p.By);

        // The prompt carries the knowledge pack, the project goal and all three versions.
        List<ChatMessage> first = client.Requests[0].Messages;
        Assert.Equal(ChatRole.System, first[0].Role);
        Assert.Contains("CP850", first[0].Text);
        Assert.Contains("Bring the CDO add-on", first[0].Text);
        Assert.Contains("=== BASE", first[1].Text);
        Assert.Contains("CustomerCode;", first[1].Text);
        Assert.Contains("AddonCode;", first[1].Text);
        Assert.Contains("Cust@1000 : Record 18;", first[1].Text);
        Assert.NotNull(client.Requests[0].Options?.ResponseFormat);
    }

    [Fact]
    public async Task Proposer_keeps_a_rejected_proposal_visible_but_does_not_store_it()
    {
        Workspace ws = Conflicting();
        (MergeRun run, ObjectMerge om, MergeConflict c) = TheConflict(ws);
        var client = new FakeChatClient((_, _) => FakeChatClient.Answer("Manual", "garbage"));

        ConflictProposal p = await new ConflictProposer(client, new AiSettings()).ProposeAsync(run, om, c);

        Assert.False(p.Check!.IsValid);
        Assert.Same(p, c.Proposal);
        Assert.Empty(ws.Project!.Proposals);
        Assert.Equal(2, client.Requests.Count);
    }

    [Fact]
    public void Proposer_parses_json_wrapped_in_prose()
    {
        ProposalAnswer? a = ConflictProposer.Parse("Here you go:\n```json\n{\"resolution\":\"TakeOther\",\"text\":\"\",\"explanation\":\"x\",\"confidence\":0.4}\n```");
        Assert.Equal("TakeOther", a!.Resolution);
        Assert.Null(ConflictProposer.Parse("no json"));
    }

    // ---- MCP propose_resolution --------------------------------------------------

    [Fact]
    public void Mcp_propose_resolution_stores_valid_and_rejects_invalid_proposals()
    {
        Workspace ws = Conflicting();
        var tools = new NavTools(ws);
        (_, _, MergeConflict c) = TheConflict(ws);

        string rejected = tools.ProposeResolution("Codeunit", 50, 1, "Manual", "x", 0.5, Both(c).Replace("AddonCode;", "Nope;"));
        Assert.StartsWith("Proposal rejected", rejected);
        Assert.Contains("Nope", rejected);
        Assert.Empty(MergeProject.Load(ws.Project!.FilePath!).Proposals);

        string stored = tools.ProposeResolution("Codeunit", 50, 1, "TargetThenOther", "both lines", 0.7);
        Assert.StartsWith("Proposal stored", stored);
        Assert.Equal("TargetThenOther", Assert.Single(MergeProject.Load(ws.Project.FilePath!).Proposals).Resolution);
    }

    // ---- chat ---------------------------------------------------------------------

    [Fact]
    public async Task Chat_runs_the_shared_tools_and_keeps_the_history()
    {
        Workspace ws = Conflicting();
        var client = new FakeChatClient(
            (_, _) => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call1", "get_merge_conflicts", new Dictionary<string, object?> { ["type"] = "Codeunit", ["id"] = 50 })])),
            (msgs, _) => FakeChatClient.Text("Both sides changed line 2: " +
                (msgs.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Result?.ToString()?.Contains("BothChanged") == true ? "seen" : "missing")));
        var chat = new NavChatSession(client, new AiSettings(), ws);

        var events = new List<ChatEvent>();
        await foreach (ChatEvent e in chat.SendAsync("What conflicts?", "Codeunit 50 Test"))
            events.Add(e);

        ChatToolCall call = Assert.Single(events.OfType<ChatToolCall>());
        Assert.Equal("get_merge_conflicts", call.Tool);
        Assert.Contains("id=50", call.Summary);
        Assert.Equal("Both sides changed line 2: seen", string.Concat(events.OfType<ChatTextDelta>().Select(t => t.Text)));

        // Tools offered: read tools and propose_resolution, but not the ones the UI owns.
        IList<AITool> offered = client.Requests[0].Options!.Tools!;
        Assert.Contains(offered, t => t.Name == "propose_resolution");
        Assert.DoesNotContain(offered, t => t.Name is "add_export" or "open_merge_project" or "merge_project");
        Assert.Contains("[Selected in the merge window: Codeunit 50 Test]", client.Requests[0].Messages.Last().Text);

        // History: user, assistant tool call, tool result, assistant answer.
        Assert.Equal(ChatRole.User, chat.History[0].Role);
        Assert.Equal("Both sides changed line 2: seen", chat.History[^1].Text);
    }

    [Fact]
    public void All_chat_tools_exist_in_the_mcp_tool_set()
    {
        IList<AITool> tools = NavChatSession.CreateTools(new NavTools(new Workspace()));
        Assert.Equal(NavChatSession.ChatTools.Order(), tools.Select(t => t.Name).Order());
    }

    // ---- call log, settings, key store ----------------------------------------------

    [Fact]
    public async Task Every_call_is_logged_without_leaking_bookkeeping_to_the_provider()
    {
        var inner = new FakeChatClient((_, _) => FakeChatClient.Text("ok", 1234, 56));
        var log = new AiCallLog(inner, "Claude", "claude-opus-5-5", _dir);
        AiCallEntry? seen = null;
        log.Logged += e => seen = e;

        await log.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], AiClientFactory.Options(new AiSettings(), "proposal", "BRR"));

        Assert.Equal("proposal", seen!.Purpose);
        Assert.Equal("BRR", seen.Project);
        Assert.Equal(1234, seen.InputTokens);
        Assert.Equal(56, seen.OutputTokens);
        Assert.DoesNotContain(inner.Requests[0].Options!.AdditionalProperties!.Keys, k => k.StartsWith("nov.", StringComparison.Ordinal));
        string line = Assert.Single(File.ReadAllLines(Assert.Single(Directory.GetFiles(_dir, "*.jsonl"))));
        Assert.Contains("\"Purpose\":\"proposal\"", line);
        Assert.DoesNotContain("hi", line.Replace("\"", ""), StringComparison.Ordinal); // no prompt text in the log
    }

    [Fact]
    public void Settings_round_trip_and_default_to_claude_opus()
    {
        string file = Path.Combine(_dir, "ai.json");
        Assert.Equal("claude-opus-5-5", AiSettings.Load(file).Model);
        new AiSettings { Provider = AiProvider.Grok, GrokModel = "grok-x", Effort = "medium" }.Save(file);
        AiSettings s = AiSettings.Load(file);
        Assert.Equal(AiProvider.Grok, s.Provider);
        Assert.Equal("grok-x", s.Model);
        Assert.Null(AiClientFactory.Options(s, "chat", null).Reasoning); // effort is a Claude setting
    }

    [Fact]
    public void Api_keys_round_trip_through_the_credential_manager()
    {
        if (!OperatingSystem.IsWindows())
            return;
        string target = "NavObjectViewer/Test-" + Guid.NewGuid().ToString("N");
        try
        {
            Assert.Null(SecretStore.Read(target));
            SecretStore.Write(target, "sk-test-äöü-123");
            Assert.Equal("sk-test-äöü-123", SecretStore.Read(target));
        }
        finally
        {
            SecretStore.Delete(target);
        }
        Assert.Null(SecretStore.Read(target));
    }

    [Fact]
    public void Knowledge_pack_is_embedded()
    {
        Assert.Contains("Version List", AiPrompts.Knowledge);
        Assert.Contains("OptionString", AiPrompts.Knowledge);
    }
}
