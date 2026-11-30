using ModelContextProtocol;
using NavObjectViewer.Core.Projects;
using NavObjectViewer.Mcp;
using Xunit;

namespace NavObjectViewer.Tests;

public sealed class NavToolsTests : IDisposable
{
    private readonly string _left = Versions.WriteTemp(Versions.Page("NAVW19.00") + Versions.Codeunit(50000, "EXIT;"));
    private readonly string _right = Versions.WriteTemp(
        Versions.Page("NAVW19.00,CDO5.00", Versions.Action, Versions.Control) + Versions.Codeunit(50000, "ERROR('changed');"));

    private readonly NavTools _tools = new(new Workspace());

    public NavToolsTests()
    {
        _tools.OpenExport(_left, "old");
        _tools.OpenExport(_right, "new");
    }

    public void Dispose()
    {
        File.Delete(_left);
        File.Delete(_right);
    }

    [Fact]
    public void List_and_compare_sources()
    {
        Assert.Contains("Codeunit 50000 Test 50000", _tools.ListObjects("new", idFrom: 50000));
        Assert.DoesNotContain("Page 21", _tools.ListObjects("new", idFrom: 50000));

        string cmp = _tools.CompareSources("old", "new");
        Assert.Contains("Changed 2", cmp);
        Assert.Contains("Changed      Page 21 Customer Card", cmp);
    }

    [Fact]
    public void Outline_lists_sections_actions_and_procedures()
    {
        string outline = _tools.GetObjectOutline("new", "PAG", 21);
        Assert.Contains("ActionList", outline);
        Assert.Contains("6175271", outline);
        Assert.Contains("CONTROLS", outline);

        Assert.Contains("PROCEDURE Run@1();", _tools.GetObjectOutline("new", "Codeunit", 50000));
    }

    [Fact]
    public void Text_by_part_and_procedure_by_name()
    {
        string action = _tools.GetObjectText("new", "Page", 21, ["PROPERTIES", "ActionList", "6175271"]);
        Assert.Contains("Name=CDOEMail", action);
        Assert.DoesNotContain("SourceTable", action);

        Assert.Contains("ERROR('changed');", _tools.GetProcedure("new", "COD", 50000, "run"));

        string windowed = _tools.GetObjectText("new", "Page", 21, startLine: 1, maxLines: 3);
        Assert.Contains("more lines", windowed);
    }

    [Fact]
    public void Diff_object_shows_semantic_changes_with_line_diff()
    {
        string diff = _tools.DiffObject("old", "new", "Page", 21);
        Assert.Contains("Added    PROPERTIES/ActionList/6175271", diff);
        Assert.Contains("+       { 6175271", diff);

        string code = _tools.DiffObject("old", "new", "Codeunit", 50000);
        Assert.Contains("-       EXIT;", code);
        Assert.Contains("+       ERROR('changed');", code);
    }

    [Fact]
    public void Search_finds_code_lines()
    {
        string hits = _tools.SearchCode("new", "error('changed')");
        Assert.Contains("1 matches in 1 objects", hits);
        Assert.Contains("ERROR('changed');", hits);
    }

    [Fact]
    public void Errors_are_reported_as_mcp_exceptions_with_a_useful_message()
    {
        McpException missing = Assert.Throws<McpException>(() => _tools.GetObjectOutline("nope", "Table", 1));
        Assert.Contains("No source 'nope'", missing.Message);

        Assert.Throws<McpException>(() => _tools.GetObjectOutline("new", "Table", 999));
        Assert.Throws<McpException>(() => _tools.OpenExport(@"C:\does\not\exist.txt"));
        Assert.Throws<McpException>(() => _tools.GetObjectText("new", "Page", 21, ["NOPE"]));
    }
}
