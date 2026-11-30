using NavObjectViewer.Core.Compare;
using NavObjectViewer.Core.Model;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Projects;
using NavObjectViewer.Core.Services;
using Xunit;

namespace NavObjectViewer.Tests;

/// <summary>Builds small two-version exports for compare/diff tests.</summary>
internal static class Versions
{
    public static string Page(string version, string extraAction = "", string extraControl = "", string docLine = "") => string.Join("\r\n",
    new[]
    {
        "OBJECT Page 21 Customer Card",
        "{",
        "  OBJECT-PROPERTIES",
        "  {",
        "    Date=01.01.20;",
        "    Time=12:00:00;",
        $"    Version List={version};",
        "  }",
        "  PROPERTIES",
        "  {",
        "    SourceTable=Table18;",
        "    ActionList=ACTIONS",
        "    {",
        "      { 1900000003;0 ;ActionContainer;",
        "                      ActionContainerType=RelatedInformation }",
        extraAction,
        "    }",
        "  }",
        "  CONTROLS",
        "  {",
        "    { 1   ;0   ;Container ;",
        "                ContainerType=ContentArea }",
        "",
        "    { 2   ;1   ;Field     ;",
        "                SourceExpr=\"No.\" }",
        "",
        extraControl,
        "  }",
        "  CODE",
        "  {",
        "",
        "    BEGIN",
        "    {",
        docLine,
        "    }",
        "    END.",
        "  }",
        "}",
        "",
        "",
    });

    public const string Action = "      { 6175271 ;2   ;Action    ;\r\n                      Name=CDOEMail }";
    public const string Control = "    { 6175272 ;1   ;Part      ;\r\n                PagePartID=Page6175280 }\r\n";

    public static string Codeunit(int id, string body) => string.Join("\r\n",
    [
        $"OBJECT Codeunit {id} Test {id}",
        "{",
        "  OBJECT-PROPERTIES",
        "  {",
        "    Version List=ABC;",
        "  }",
        "  PROPERTIES",
        "  {",
        "  }",
        "  CODE",
        "  {",
        "",
        "    PROCEDURE Run@1();",
        "    BEGIN",
        $"      {body}",
        "    END;",
        "",
        "    BEGIN",
        "    END.",
        "  }",
        "}",
        "",
        "",
    ]);

    public static string WriteTemp(string content)
    {
        string path = Path.Combine(Path.GetTempPath(), "navcmp-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllBytes(path, Encodings.Nav.GetBytes(content));
        return path;
    }

    public static CalObject Parse(string content) => CalParser.Parse(Encodings.Nav.GetBytes(content));
}

public sealed class CompareTests : IDisposable
{
    private readonly List<string> _files = [];

    public void Dispose()
    {
        foreach (string f in _files)
            try { File.Delete(f); } catch { /* best effort */ }
    }

    private List<NavObject> Index(string content)
    {
        string path = Versions.WriteTemp(content);
        _files.Add(path);
        return new ObjectIndexer().IndexFile(path);
    }

    [Fact]
    public void Project_compare_classifies_every_status()
    {
        List<NavObject> left = Index(
            Versions.Codeunit(1, "EXIT;") + Versions.Codeunit(2, "EXIT;") + Versions.Codeunit(3, "EXIT;")
            + Versions.Codeunit(4, "EXIT;"));
        List<NavObject> right = Index(
            Versions.Codeunit(1, "EXIT;") + Versions.Codeunit(2, "EXIT;   ").Replace("Version List=ABC", "Version List=ABC,XYZ")
            + Versions.Codeunit(3, "ERROR('x');") + Versions.Codeunit(5, "EXIT;"));

        List<ObjectComparison> result = ProjectComparer.Compare(left, right);

        Assert.Equal(
            [CompareStatus.Identical, CompareStatus.MetadataOnly, CompareStatus.Changed, CompareStatus.OnlyLeft, CompareStatus.OnlyRight],
            result.Select(r => r.Status));
        Assert.Equal([1, 2, 3, 4, 5], result.Select(r => r.Id));
    }

    [Fact]
    public void Semantic_diff_reports_added_action_and_control_and_ignores_timestamps()
    {
        CalObject left = Versions.Parse(Versions.Page("NAVW19.00"));
        CalObject right = Versions.Parse(Versions.Page("NAVW19.00,CDO5.00", Versions.Action, Versions.Control, "      >> CDO")
            .Replace("Date=01.01.20", "Date=24.12.25"));

        ObjectDiff diff = SemanticDiff.Compare(left, right);

        Assert.Equal(
            ["Changed OBJECT-PROPERTIES/Version List", "Added PROPERTIES/ActionList/6175271", "Added CONTROLS/6175272", "Changed CODE/Documentation"],
            diff.Changes.Select(c => $"{c.Kind} {c.Path}"));
    }

    [Fact]
    public void Semantic_diff_can_ignore_the_version_list_and_reports_no_changes_for_whitespace()
    {
        CalObject left = Versions.Parse(Versions.Page("NAVW19.00"));
        CalObject right = Versions.Parse(Versions.Page("NAVW19.00,CDO5.00").Replace("SourceTable=Table18;", "SourceTable=Table18;   "));

        Assert.False(SemanticDiff.Compare(left, right, new DiffOptions { IgnoreVersionList = true }).HasChanges);
        Assert.True(SemanticDiff.Compare(left, right).HasChanges);
    }

    [Fact]
    public void Semantic_diff_detects_removed_and_changed_procedure_bodies()
    {
        CalObject left = Versions.Parse(Versions.Codeunit(1, "EXIT;"));
        CalObject right = Versions.Parse(Versions.Codeunit(1, "ERROR('x');"));

        NodeDiff change = Assert.Single(SemanticDiff.Compare(left, right).Changes);
        Assert.Equal("CODE/Run@1", change.Path);
        Assert.Equal(DiffKind.Changed, change.Kind);

        string unified = LineDiff.Unified(SemanticDiff.Compare(left, right).LeftText(change), SemanticDiff.Compare(left, right).RightText(change));
        Assert.Contains("-       EXIT;", unified);
        Assert.Contains("+       ERROR('x');", unified);
    }

    [Fact]
    public void Controls_in_a_different_order_count_as_changed()
    {
        string page = Versions.Page("V");
        string swapped = page.Replace(
            "    { 1   ;0   ;Container ;\r\n                ContainerType=ContentArea }\r\n\r\n    { 2   ;1   ;Field     ;\r\n                SourceExpr=\"No.\" }\r\n",
            "    { 2   ;1   ;Field     ;\r\n                SourceExpr=\"No.\" }\r\n\r\n    { 1   ;0   ;Container ;\r\n                ContainerType=ContentArea }\r\n");
        Assert.NotEqual(page, swapped);

        NodeDiff change = Assert.Single(SemanticDiff.Compare(Versions.Parse(page), Versions.Parse(swapped)).Changes);
        Assert.Equal("CONTROLS", change.Path);
    }

    [Fact]
    public void Side_by_side_diff_aligns_both_panes()
    {
        SideBySide sbs = LineDiff.SideBySide("a\nb\nc", "a\nx\nc\nd");
        Assert.Equal(sbs.Left.Count, sbs.Right.Count);
        Assert.True(sbs.HasChanges);
        Assert.Contains(sbs.Right, l => l.Text == "d" && l.Change == LineChange.Inserted);
    }

    [Fact]
    public void Merge_project_round_trips_and_resolves_relative_paths()
    {
        string dir = Path.Combine(Path.GetTempPath(), "navproj-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "base.txt"), Encodings.Nav.GetBytes(Versions.Codeunit(1, "EXIT;")));
            File.WriteAllBytes(Path.Combine(dir, "addon.txt"), Encodings.Nav.GetBytes(Versions.Codeunit(1, "ERROR('a');")));
            File.WriteAllBytes(Path.Combine(dir, "customer.txt"), Encodings.Nav.GetBytes(Versions.Codeunit(1, "ERROR('c');")));

            var project = new MergeProject
            {
                Name = "CDO into customer",
                Goal = "Merge the add-on into the customer database; customer code wins in posting.",
                Sources =
                [
                    new ProjectSource { Role = SourceRole.Base, Label = "NAV 2016 CU5", Path = "base.txt" },
                    new ProjectSource { Role = SourceRole.A, Label = "CDO 5.00", Path = "addon.txt" },
                    new ProjectSource { Role = SourceRole.B, Label = "Customer", Path = "customer.txt" },
                ],
                Rules = new ProjectRules { IdRangesA = ["6175270..6175399"], VersionTag = "CDO5.00" },
            };
            string file = Path.Combine(dir, "test" + MergeProject.Extension);
            project.Save(file);

            MergeProject loaded = MergeProject.Load(file);
            Assert.Equal(project.Goal, loaded.Goal);
            Assert.Equal(["6175270..6175399"], loaded.Rules.IdRangesA);
            Assert.Equal(Path.Combine(dir, "addon.txt"), loaded.ResolvePath(loaded.Source(SourceRole.A)!));

            var ws = new Workspace();
            ws.OpenProject(file);
            Assert.Equal(["a", "b", "base"], ws.Sources.Select(s => s.Alias));
            Assert.Equal(CompareStatus.Changed,
                ProjectComparer.Compare(ws.Get("base").Objects, ws.Get("a").Objects).Single().Status);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Binary_fob_files_are_rejected_and_skipped_in_folders()
    {
        string dir = Path.Combine(Path.GetTempPath(), "navfob-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string fob = Path.Combine(dir, "objects.txt");
            File.WriteAllBytes(fob, [(byte)'T', (byte)'a', 0, 0, 1, 2, 3]);
            File.WriteAllBytes(Path.Combine(dir, "real.txt"), Encodings.Nav.GetBytes(Versions.Codeunit(7, "EXIT;")));

            Assert.Throws<InvalidDataException>(() => new ObjectIndexer().IndexFile(fob));
            Assert.Equal([7], new ObjectIndexer().IndexDirectory(dir).Select(o => o.Id));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Object_types_parse_from_names_and_prefixes()
    {
        Assert.Equal(NavObjectType.Table, NavObjectTypes.ParseLoose("TAB"));
        Assert.Equal(NavObjectType.Codeunit, NavObjectTypes.ParseLoose("codeunit"));
        Assert.Equal(NavObjectType.Query, NavObjectTypes.ParseLoose("que"));
        Assert.Equal(NavObjectType.Unknown, NavObjectTypes.ParseLoose("nope"));
    }
}
