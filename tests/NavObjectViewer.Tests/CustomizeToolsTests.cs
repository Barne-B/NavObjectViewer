using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NavObjectViewer.Ai;
using NavObjectViewer.Core.Customize;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Mcp;
using Xunit;

namespace NavObjectViewer.Tests;

public class CustomizeToolsTests : IDisposable
{
    private readonly CustomizeFixture _f = new();
    private readonly NavTools _tools;
    private static readonly List<string> Log = [];

    public CustomizeToolsTests() => _tools = new NavTools(_f.Workspace);

    public void Dispose() => _f.Dispose();

    [Fact]
    public void Work_source_shows_the_object_with_its_changes()
    {
        Assert.Contains("unchanged", _tools.GetObjectOutline("work", "Codeunit", 50001));

        string result = _tools.EditObject("Codeunit", 50001, "      MESSAGE(Item.Description);", "      MESSAGE(Item.\"No.\");", "show the number");
        Assert.Contains("Checks pass", result);

        Assert.Contains("MESSAGE(Item.\"No.\");", _tools.GetProcedure("work", "Codeunit", 50001, "DoIt"));
        Assert.Contains("MESSAGE(Item.Description);", _tools.GetProcedure("b", "Codeunit", 50001, "DoIt"));
        Assert.Contains("pending change", _tools.GetObjectOutline("work", "Codeunit", 50001));
    }

    [Fact]
    public void Failed_checks_are_reported_to_the_client()
    {
        string result = _tools.EditObject("Codeunit", 50001, "MESSAGE(Item.Description);", "MESSAGE(Item.Descriptio);", "typo");

        Assert.Contains("CHECKS FAIL", result);
        Assert.Contains("Descriptio", result);
        Assert.Contains("1 error(s)", _tools.GetChanges());
    }

    [Fact]
    public void Part_tools_insert_and_replace_by_key_chain()
    {
        Assert.Contains("Checks pass", _tools.InsertPart("Table", 50000, ["FIELDS"], "    { 3   ;   ;Color               ;Code10        }", "new field"));
        Assert.Contains("Checks pass", _tools.ReplacePart("Codeunit", 50001, ["CODE", "DoIt"],
            "    PROCEDURE DoIt@1();\r\n    VAR\r\n      Item@1000 : Record 50000;\r\n    BEGIN\r\n      Item.GET('X');\r\n      MESSAGE(Item.Color);\r\n    END;\r\n",
            "show the color"));

        string change = _tools.GetChange("Codeunit", 50001);
        Assert.Contains("+       MESSAGE(Item.Color);", change);
        Assert.Contains("-       MESSAGE(Item.Description);", change);
    }

    [Fact]
    public void Edit_errors_come_back_as_tool_errors()
    {
        var e = Assert.Throws<McpException>(() => _tools.EditObject("Codeunit", 50001, "NotThere;", "X;", "x"));
        Assert.Contains("oldText was not found", e.Message);
        Assert.Throws<McpException>(() => _tools.ReplacePart("Codeunit", 50001, ["CODE", "Missing"], "", "x"));
    }

    [Fact]
    public void Create_revert_and_free_ids()
    {
        Assert.Equal("Free Codeunit numbers: 50000, 50002", _tools.GetFreeIds("Codeunit", 2));
        string text = CustomizeFixture.CodeunitText.Replace("50001 Test Mgt", "50002 New Mgt");
        Assert.Contains("new object", _tools.CreateObject(text, "new"));
        Assert.Contains("Codeunit 50002 New Mgt", _tools.GetChanges());

        Assert.Contains("removed", _tools.RevertChange("Codeunit", 50002));
        Assert.Contains("No changes", _tools.GetChanges());
    }

    [Fact]
    public void Compile_errors_point_at_the_lines_of_the_change()
    {
        Assert.Contains("No compile", _tools.GetCompileErrors());
        _tools.EditObject("Codeunit", 50001, "MESSAGE(Item.Description);", "MESSAGE(Item.Description);\r\n      Gizmo := 1;", "x");

        _f.Session.SetCompileErrors([new CompileError(NavObjectType.Codeunit, 50001, "Test Mgt",
            "You have specified an unknown variable. ⏎ Gizmo ⏎ Define the variable.", "Gizmo")]);

        string result = _tools.GetCompileErrors();
        Assert.Contains("\"Gizmo\" occurs at line(s)", result);
        Assert.Contains("Gizmo := 1;", result);
    }

    [Fact]
    public void Edits_run_through_the_owner_dispatcher()
    {
        int dispatched = 0;
        _f.Workspace.Dispatch = a => { dispatched++; a(); };
        _tools.EditObject("Codeunit", 50001, "MESSAGE(Item.Description);", "MESSAGE(Item.\"No.\");", "x");
        Assert.Equal(1, dispatched);
    }

    [Fact]
    public void App_owned_workspace_refuses_opening_and_adding_exports()
    {
        _f.Workspace.OwnedByApp = true;
        Assert.Throws<McpException>(() => _tools.OpenExport(_f.ProjectFile));
        Assert.Throws<McpException>(() => _tools.OpenMergeProject(_f.ProjectFile));
        Assert.Throws<McpException>(() => _tools.AddExport("b", _f.ProjectFile));
    }

    [Fact]
    public void Customize_tools_refuse_without_a_customize_project()
        => Assert.Throws<McpException>(() => new NavTools(new Core.Projects.Workspace()).GetChanges());

    [Fact]
    public void Chat_offers_the_customize_tools_in_a_customize_project()
    {
        IList<AITool> tools = NavChatSession.CreateTools(new NavTools(_f.Workspace), NavChatSession.CustomizeChatTools);
        Assert.Equal(NavChatSession.CustomizeChatTools.Order(), tools.Select(t => t.Name).Order());
        Assert.DoesNotContain(tools, t => t.Name == "revert_change");
        Assert.Contains("# Current customize project", AiPrompts.ProjectContext(_f.Workspace.Project!, null));
    }

    [Fact]
    public async Task Chat_customization_lands_as_a_checked_change_for_review()
    {
        var client = new FakeChatClient(
            (_, _) => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("c1", "insert_part", new Dictionary<string, object?>
                {
                    ["type"] = "Table", ["id"] = 50000, ["after"] = new[] { "FIELDS" },
                    ["text"] = "    { 3   ;   ;Color               ;Code10        }", ["explanation"] = "new field",
                })])),
            (_, _) => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("c2", "edit_object", new Dictionary<string, object?>
                {
                    ["type"] = "Codeunit", ["id"] = 50001, ["oldText"] = "MESSAGE(Item.Description);",
                    ["newText"] = "MESSAGE(Item.Color);", ["explanation"] = "show the color",
                })])),
            (_, _) => FakeChatClient.Text("Added the field and show it. Review both changes."));
        var chat = new NavChatSession(client, new AiSettings(), _f.Workspace);

        var events = new List<ChatEvent>();
        await foreach (ChatEvent e in chat.SendAsync("Add a Color field and show it in DoIt", "Codeunit 50001 Test Mgt"))
            events.Add(e);

        Assert.DoesNotContain(events.OfType<ChatToolResult>(), r => r.Failed);
        Assert.Equal(2, _f.Session.Changes.Count);
        Assert.All(_f.Session.Changes, c => Assert.True(c.CanAccept, c.Check!.Format()));
        Assert.All(_f.Session.Changes, c => Assert.Equal("AI chat", c.Edits.Single().By));
        Assert.Contains(client.Requests[0].Options!.Tools!, t => t.Name == "edit_object");
        Assert.Contains("[Selected in the customize window:", client.Requests[0].Messages.Last().Text);

        // review clicks only: accept all, export
        Assert.Equal(2, _f.Session.AcceptAllValid());
        string file = Path.Combine(_f.Directory, "out.txt");
        Assert.Equal(2, ChangeOutput.WriteCombined(_f.Session.Changes, file, _f.Session.Rules, DateTime.Now));
    }

    [Fact]
    public async Task Inline_edit_replaces_the_selection_and_retries_once_on_failed_checks()
    {
        string current = _f.Session.CurrentText(NavObjectType.Codeunit, 50001);
        int line = Array.FindIndex(current.Split("\r\n"), l => l.Contains("MESSAGE(Item.Description);"));
        var client = new FakeChatClient(
            (_, _) => FakeChatClient.Text(JsonSerializer.Serialize(new { replacement = "      MESSAGE(Item.Colour);", explanation = "x" })),
            (_, _) => FakeChatClient.Text(JsonSerializer.Serialize(new { replacement = "      MESSAGE(Item.\"No.\");", explanation = "number" })));

        InlineEditResult result = await new InlineEditor(client, new AiSettings())
            .EditAsync(_f.Workspace, NavObjectType.Codeunit, 50001, line, line, "show the number instead");

        Assert.True(result.Check.IsValid, result.Check.Format());
        Assert.Contains("      MESSAGE(Item.\"No.\");\r\n    END;", result.NewText);
        Assert.Equal(2, client.Requests.Count);
        Assert.Contains("Colour", client.Requests[1].Messages.Last().Text);
        Assert.Contains(">", client.Requests[0].Messages[1].Text);
        Assert.Empty(_f.Session.Changes); // nothing stored until the user applies it
    }

    [Fact]
    public async Task Attached_client_works_on_the_live_workspace()
    {
        await using LiveMcpHost? host = LiveMcpHost.TryStart(() => _f.Workspace);
        if (host is null)
            return; // the app is running on this machine and owns the pipe
        host.ClientsChanged += n => Log.Add($"clients={n}");
        host.Failed += ex => Log.Add(ex.ToString());

        await using var pipe = new NamedPipeClientStream(".", LiveMcpHost.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(5000);
        await using McpClient client = await McpClient.CreateAsync(new StreamClientTransport(pipe, pipe));

        IList<McpClientTool> tools = await client.ListToolsAsync();
        Assert.Contains(tools, t => t.Name == "edit_object");
        Assert.Contains(tools, t => t.Name == "list_sources");
        Assert.Contains("attached", client.ServerInstructions);

        CallToolResult result = await client.CallToolAsync("edit_object", new Dictionary<string, object?>
        {
            ["type"] = "Codeunit",
            ["id"] = 50001,
            ["oldText"] = "MESSAGE(Item.Description);",
            ["newText"] = "MESSAGE(Item.\"No.\");",
            ["explanation"] = "via pipe",
        });
        Assert.NotEqual(true, result.IsError);
        Assert.Equal("via pipe", Assert.Single(_f.Session.Changes).Edits.Single().Description);
        Assert.True(host.Clients == 1, $"clients {host.Clients}, log: {string.Join(" / ", Log)}");
    }
}
