using NavObjectViewer.Core.Merge;
using NavObjectViewer.Core.Model;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Projects;
using NavObjectViewer.Core.Services;
using Xunit;

namespace NavObjectViewer.Tests;

public class TextMerge3Tests
{
    private static readonly string[] Base = ["a", "b", "c", "d", "e", "f"];

    [Fact]
    public void Non_overlapping_changes_of_both_sides_are_combined()
    {
        TextMergeResult r = TextMerge3.Merge(Base, ["a", "B", "c", "d", "e", "f"], ["a", "b", "c", "d", "E", "f", "g"]);
        Assert.False(r.HasConflicts);
        Assert.Equal(["a", "B", "c", "d", "E", "f", "g"], r.Lines);
    }

    [Fact]
    public void Identical_changes_are_not_a_conflict()
    {
        TextMergeResult r = TextMerge3.Merge(Base, ["a", "X", "c", "d", "e", "f"], ["a", "X", "c", "d", "e", "f"]);
        Assert.False(r.HasConflicts);
        Assert.Equal(["a", "X", "c", "d", "e", "f"], r.Lines);
    }

    [Fact]
    public void Overlapping_changes_conflict_and_keep_the_target_with_both_variants()
    {
        TextMergeResult r = TextMerge3.Merge(Base, ["a", "T", "c", "d", "e", "f"], ["a", "O", "c", "d", "e", "f"]);
        Assert.Equal(1, r.ConflictCount);
        Assert.Equal(["a", "T", "c", "d", "e", "f"], r.Lines);
        Assert.Equal(["a", "T", "O", "c", "d", "e", "f"], r.LinesTargetFirst);
        Assert.Equal(["a", "O", "T", "c", "d", "e", "f"], r.LinesOtherFirst);
    }

    [Fact]
    public void Adjacent_changes_are_treated_as_a_conflict()
    {
        TextMergeResult r = TextMerge3.Merge(Base, ["a", "B", "c", "d", "e", "f"], ["a", "b", "C", "d", "e", "f"]);
        Assert.Equal(1, r.ConflictCount);
    }

    [Fact]
    public void Text_overload_keeps_crlf_and_trailing_blank_lines()
    {
        (string text, int conflicts, _, _) = TextMerge3.Merge("x\r\ny\r\n\r\n", "x\r\nY\r\n\r\n", "x\r\ny\r\n\r\nz\r\n");
        Assert.Equal(0, conflicts);
        Assert.Equal("x\r\nY\r\n\r\nz\r\n", text);
    }

    [Fact]
    public void Line_differ_reproduces_the_target_for_many_generated_cases()
    {
        var rng = new Random(4711); // fixed seed: deterministic cases
        for (int round = 0; round < 300; round++)
        {
            string[] a = Enumerable.Range(0, rng.Next(0, 40)).Select(_ => ((char)('a' + rng.Next(5))).ToString()).ToArray();
            string[] b = Enumerable.Range(0, rng.Next(0, 40)).Select(_ => ((char)('a' + rng.Next(5))).ToString()).ToArray();
            var rebuilt = new List<string>();
            int pos = 0;
            foreach (LineHunk h in LineDiffer.Diff(a, b))
            {
                rebuilt.AddRange(a[pos..h.AStart]);
                rebuilt.AddRange(b[h.BStart..h.BEnd]);
                pos = h.AEnd;
            }
            rebuilt.AddRange(a[pos..]);
            Assert.Equal(b, rebuilt);
        }
    }
}

public class VersionListMergerTests
{
    [Fact]
    public void Each_family_takes_the_changed_side_and_new_families_are_kept()
        => Assert.Equal("NAVW19.00.00.45480,CDO5.00,BRR",
            VersionListMerger.Merge("NAVW19.00,CDO2.00", "NAVW19.00,CDO2.00,BRR", "NAVW19.00.00.45480,CDO5.00"));

    [Fact]
    public void Both_changed_takes_the_higher_version()
        => Assert.Equal("NAVW19.00.00.48466",
            VersionListMerger.Merge("NAVW19.00", "NAVW19.00.00.45480", "NAVW19.00.00.48466"));

    [Fact]
    public void Removal_by_one_side_wins_when_the_other_left_it_alone()
        => Assert.Equal("NAVW19.00", VersionListMerger.Merge("NAVW19.00,OLD1.0", "NAVW19.00", "NAVW19.00,OLD1.0"));

    [Fact]
    public void Families_are_detected_including_localization()
    {
        Assert.Equal("NAVW1", VersionListMerger.FamilyOf("NAVW114.00"));
        Assert.Equal("EQMW1", VersionListMerger.FamilyOf("EQMW19.00"));
        Assert.Equal("CDO", VersionListMerger.FamilyOf("CDO2.00"));
        Assert.Equal("BRR", VersionListMerger.FamilyOf("BRR"));
        Assert.True(VersionListMerger.CompareVersions("NAVW19.00.00.45480", "NAVW19.00.00.4548") > 0);
    }

    [Fact]
    public void Tag_replaces_its_family_or_is_appended()
    {
        Assert.Equal("NAVW19.00,CDO5.00,BRR", VersionListMerger.ApplyTag("NAVW19.00,CDO2.00,BRR", "CDO5.00"));
        Assert.Equal("NAVW19.00,CDO5.00", VersionListMerger.ApplyTag("NAVW19.00", "CDO5.00"));
    }
}

public sealed class ProjectMergerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "navmerge-" + Guid.NewGuid().ToString("N"));

    public ProjectMergerTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // A page plus a codeunit; the code body has numbered lines so each side can change one.
    private static string Page(string version, string actions = "", string body = "", string extraFields = "") => string.Join("\r\n",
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
        actions,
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
        extraFields,
        "  }",
        "  CODE",
        "  {",
        "",
        "    PROCEDURE Check@1();",
        "    BEGIN",
        body.Length > 0 ? body : "      Line1;\r\n      Line2;\r\n      Line3;\r\n      Line4;\r\n      Line5;",
        "    END;",
        "",
        "    BEGIN",
        "    END.",
        "  }",
        "}",
        "",
        "");

    private static string Body(params (int Line, string Text)[] changes)
    {
        string[] lines = ["      Line1;", "      Line2;", "      Line3;", "      Line4;", "      Line5;"];
        foreach ((int line, string text) in changes)
            lines[line - 1] = "      " + text;
        return string.Join("\r\n", lines);
    }

    private const string AddonAction = "      { 6175271 ;2   ;Action    ;\r\n                      Name=CDOEMail }";
    private const string CustomerAction = "      { 50000   ;2   ;Action    ;\r\n                      Name=CustomerThing }";

    private static string Codeunit(int id, string body, string version = "NAVW19.00") => string.Join("\r\n",
        $"OBJECT Codeunit {id} Test {id}",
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
        "");

    private Workspace Project(string @base, string a, string b, Action<MergeProject>? configure = null)
    {
        File.WriteAllBytes(Path.Combine(_dir, "base.txt"), Encodings.Nav.GetBytes(@base));
        File.WriteAllBytes(Path.Combine(_dir, "a.txt"), Encodings.Nav.GetBytes(a));
        File.WriteAllBytes(Path.Combine(_dir, "b.txt"), Encodings.Nav.GetBytes(b));
        var p = new MergeProject
        {
            Name = "Test",
            Direction = MergeDirection.AIntoB,
            Sources =
            [
                new ProjectSource { Role = SourceRole.Base, Path = "base.txt" },
                new ProjectSource { Role = SourceRole.A, Path = "a.txt" },
                new ProjectSource { Role = SourceRole.B, Path = "b.txt" },
            ],
        };
        configure?.Invoke(p);
        string file = Path.Combine(_dir, "p.navmerge");
        p.Save(file);
        var ws = new Workspace();
        ws.OpenProject(file);
        return ws;
    }

    /// <summary>Treat all three exports as complete database exports (a missing object was deleted).</summary>
    private static void Complete(MergeProject p) => p.Sources.ForEach(src => src.Complete = true);

    private static string Text(ObjectMerge om) => Encodings.Nav.GetString(om.Result!);

    [Fact]
    public void Add_on_and_customer_changes_merge_without_conflict()
    {
        Workspace ws = Project(
            Page("NAVW19.00"),
            Page("NAVW19.00,CDO5.00", AddonAction, Body((2, "CDOHook;"))),
            Page("NAVW19.00,BRR", CustomerAction, Body((5, "CustomerCode;"))),
            p => p.Rules.VersionTag = "CDO5.00");

        MergeRun run = ProjectMerger.Run(ws);
        ObjectMerge page = run.Find(NavObjectType.Page, 21)!;

        Assert.Equal(MergeOutcome.Merged, page.Outcome);
        string text = Text(page);
        Assert.Contains("Name=CDOEMail", text);
        Assert.Contains("Name=CustomerThing", text);
        Assert.Contains("      CDOHook;", text);
        Assert.Contains("      CustomerCode;", text);
        Assert.Contains("Version List=NAVW19.00,BRR,CDO5.00;", text);
        Assert.Empty(CalParser.Parse(page.Result!).Diagnostics);

        // Add-on action is placed where the add-on had it: after the container, before the customer's action.
        Assert.True(text.IndexOf("CDOEMail", StringComparison.Ordinal) < text.IndexOf("CustomerThing", StringComparison.Ordinal));
        Assert.Equal(["1900000003", "6175271", "50000"],
            CalParser.Parse(page.Result!).Find("PROPERTIES", "ActionList")!.Children
                .Where(n => n.Kind == CalNodeKind.Element).Select(n => n.Key));
    }

    [Fact]
    public void Same_line_changed_differently_is_a_conflict_that_resolves_and_replays()
    {
        Workspace ws = Project(
            Page("NAVW19.00"),
            Page("NAVW19.00", body: Body((3, "AddonVersion;"))),
            Page("NAVW19.00", body: Body((3, "CustomerVersion;"))));

        MergeRun run = ProjectMerger.Run(ws);
        ObjectMerge page = run.Find(NavObjectType.Page, 21)!;
        MergeConflict c = Assert.Single(page.Conflicts);
        Assert.Equal(MergeOutcome.Conflict, page.Outcome);
        Assert.Equal(ConflictKind.BothChanged, c.Kind);
        Assert.Equal("CODE/Check@1", c.Path);
        Assert.Contains("CustomerVersion;", Text(page)); // target kept until resolved

        c.Resolution = new ConflictResolution(Resolution.TargetThenOther);
        ProjectMerger.Remerge(run, page);
        Assert.Equal(MergeOutcome.Merged, page.Outcome);
        string merged = Text(page);
        Assert.True(merged.IndexOf("CustomerVersion;", StringComparison.Ordinal) < merged.IndexOf("AddonVersion;", StringComparison.Ordinal));

        // Decisions are stored in the project and applied again on a fresh run.
        ProjectMerger.SaveDecisions(run, "test");
        ws.Project!.Save(ws.Project.FilePath!);
        var ws2 = new Workspace();
        ws2.OpenProject(ws.Project.FilePath!);
        MergeRun rerun = ProjectMerger.Run(ws2);
        Assert.Equal(MergeOutcome.Merged, rerun.Find(NavObjectType.Page, 21)!.Outcome);
    }

    [Fact]
    public void Same_action_id_added_by_both_sides_is_an_id_collision_that_can_be_renumbered()
    {
        string addon = "      { 50000   ;2   ;Action    ;\r\n                      Name=AddonThing }";
        Workspace ws = Project(Page("V"), Page("V", addon), Page("V", CustomerAction), p => p.Rules.IdRangesA = ["50100..50199"]);

        MergeRun run = ProjectMerger.Run(ws);
        ObjectMerge page = run.Find(NavObjectType.Page, 21)!;
        MergeConflict c = Assert.Single(page.Conflicts);
        Assert.Equal(ConflictKind.BothInserted, c.Kind);
        Assert.Equal("PROPERTIES/ActionList/50000", c.Path);

        int? number = ProjectMerger.SuggestNumber(run, page, c);
        Assert.Equal(50100, number);

        c.Resolution = new ConflictResolution(Resolution.RenumberOther, number.ToString());
        ProjectMerger.Remerge(run, page);
        string text = Text(page);
        Assert.Contains("Name=CustomerThing", text);
        Assert.Contains("{ 50100   ;2   ;Action    ;\r\n                      Name=AddonThing", text);
        Assert.Empty(CalParser.Parse(page.Result!).Diagnostics);
    }

    [Fact]
    public void Object_level_outcomes_insert_delete_identical_and_one_sided_changes()
    {
        string @base = Codeunit(1, "EXIT;") + Codeunit(2, "EXIT;") + Codeunit(3, "EXIT;") + Codeunit(4, "EXIT;") + Codeunit(5, "EXIT;");
        string a = Codeunit(1, "EXIT;") + Codeunit(2, "ADDON;") + Codeunit(3, "EXIT;") + Codeunit(5, "SAME;") + Codeunit(6175300, "NEW;");
        string b = Codeunit(1, "EXIT;") + Codeunit(2, "EXIT;") + Codeunit(3, "CUST;") + Codeunit(4, "EXIT;") + Codeunit(5, "SAME;");

        MergeRun run = ProjectMerger.Run(Project(@base, a, b, Complete));

        Assert.Equal(MergeOutcome.Identical, run.Find(NavObjectType.Codeunit, 1)!.Outcome);    // nobody changed it
        Assert.Equal(MergeOutcome.FromOther, run.Find(NavObjectType.Codeunit, 2)!.Outcome);    // add-on only
        Assert.Equal(MergeOutcome.FromTarget, run.Find(NavObjectType.Codeunit, 3)!.Outcome);   // customer only
        Assert.Equal(MergeOutcome.Deleted, run.Find(NavObjectType.Codeunit, 4)!.Outcome);      // add-on deleted, customer untouched
        Assert.Equal(MergeOutcome.Identical, run.Find(NavObjectType.Codeunit, 5)!.Outcome);
        Assert.Equal(MergeOutcome.Inserted, run.Find(NavObjectType.Codeunit, 6175300)!.Outcome);
        Assert.Null(run.Find(NavObjectType.Codeunit, 4)!.Result);

        // Untouched objects are copied byte for byte from their side.
        Assert.Equal(Encodings.Nav.GetBytes(Codeunit(3, "CUST;")), run.Find(NavObjectType.Codeunit, 3)!.Result);
    }

    [Fact]
    public void Object_id_collision_renumbers_the_other_object_and_its_references()
    {
        string a = Codeunit(50010, "ADDON;", "ABC1.00") + Codeunit(50011, "Mgt@1000 : Codeunit 50010; CODEUNIT.RUN(50010);", "ABC1.00");
        string b = Codeunit(50010, "CUSTOMER;", "CUST1.00");

        MergeRun run = ProjectMerger.Run(Project(string.Empty, a, b));
        ObjectMerge om = run.Find(NavObjectType.Codeunit, 50010)!;
        MergeConflict c = Assert.Single(om.Conflicts);
        Assert.Equal(ConflictKind.ObjectIdCollision, c.Kind);

        c.Resolution = new ConflictResolution(Resolution.RenumberOther, "50020");
        ProjectMerger.Remerge(run, om);

        Assert.Contains("CUSTOMER;", Text(om));
        ObjectMerge moved = run.Find(NavObjectType.Codeunit, 50020)!;
        Assert.Equal("Codeunit 50010", moved.RenumberedFrom);
        Assert.StartsWith("OBJECT Codeunit 50020 Test 50010", Text(moved));
        string caller = Text(run.Find(NavObjectType.Codeunit, 50011)!);
        Assert.Contains("Codeunit 50020;", caller);
        Assert.Contains("CODEUNIT.RUN(50020)", caller);
    }

    [Fact]
    public void Modify_delete_is_a_conflict_and_standard_version_mismatch_is_warned()
    {
        string @base = Codeunit(7, "EXIT;", "NAVW19.00.00.45480");
        string a = Codeunit(7, "ADDON;", "NAVW19.00.00.45480,CDO5.00") + Codeunit(8, "X;", "NAVW19.00.00.45480");
        string b = Codeunit(8, "X;", "NAVW19.00.00.48466");

        MergeRun run = ProjectMerger.Run(Project(@base, a, b, Complete));
        ObjectMerge om = run.Find(NavObjectType.Codeunit, 7)!;
        Assert.Equal(MergeOutcome.Conflict, om.Outcome);
        Assert.Equal(ConflictKind.ModifyDelete, Assert.Single(om.Conflicts).Kind);
        Assert.Null(om.Result); // customer deleted it: deletion kept until decided
        Assert.Contains(run.Warnings, w => w.Contains("different standard versions"));
    }

    [Fact]
    public void Controls_moved_only_by_the_other_side_follow_its_order()
    {
        string extra = "    { 3   ;1   ;Field     ;\r\n                SourceExpr=Name }\r\n\r\n";
        string basePage = Page("V", extraFields: extra);
        // Add-on moves field 3 before field 2; customer changes code only.
        string moved = basePage.Replace(
            "    { 2   ;1   ;Field     ;\r\n                SourceExpr=\"No.\" }\r\n\r\n" + extra,
            extra + "    { 2   ;1   ;Field     ;\r\n                SourceExpr=\"No.\" }\r\n\r\n");
        Assert.NotEqual(basePage, moved);
        string customer = Page("V", body: Body((1, "Cust;")), extraFields: extra);

        MergeRun run = ProjectMerger.Run(Project(basePage, moved, customer));
        ObjectMerge page = run.Find(NavObjectType.Page, 21)!;

        Assert.Equal(MergeOutcome.Merged, page.Outcome);
        CalObject result = CalParser.Parse(page.Result!);
        Assert.Equal(["1", "3", "2"], result.Section("CONTROLS")!.Children.Where(c => c.Kind == CalNodeKind.Element).Select(c => c.Key));
        Assert.Contains("      Cust;", Text(page));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void Documentation_trigger_entries_of_both_sides_are_kept()
    {
        static string WithDoc(string page, string doc) => page.Replace("    BEGIN\r\n    END.", $"    BEGIN\r\n    {{\r\n      #01 base\r\n{doc}    }}\r\n    END.");
        string basePage = WithDoc(Page("V"), "");
        string addon = WithDoc(Page("V", AddonAction), "      CDO5.00 add-on entry\r\n");
        string customer = WithDoc(Page("V", CustomerAction), "      #02 customer entry\r\n");

        MergeRun run = ProjectMerger.Run(Project(basePage, addon, customer));
        ObjectMerge page = run.Find(NavObjectType.Page, 21)!;

        Assert.Equal(MergeOutcome.Merged, page.Outcome);
        string text = Text(page);
        Assert.True(text.IndexOf("#02 customer entry", StringComparison.Ordinal) < text.IndexOf("CDO5.00 add-on entry", StringComparison.Ordinal));
        Assert.Contains("#01 base", text);
    }

    [Fact]
    public void Partial_exports_treat_missing_objects_as_not_exported_and_ask_for_exports()
    {
        // Base: standard objects 1-3. Add-on (partial) delivers only what it changed.
        // Customer (partial) exported only its modified objects.
        string @base = Codeunit(1, "EXIT;") + Codeunit(2, "EXIT;") + Codeunit(3, "EXIT;");
        string a = Codeunit(2, "ADDON;", "NAVW19.00,CDO5.00") + Codeunit(3, "ADDON;", "NAVW19.00,CDO5.00")
                   + Codeunit(80, "ADDON;", "NAVW19.00,CDO5.00") + Codeunit(6175300, "NEW;", "CDO5.00");
        string b = Codeunit(1, "CUST;") + Codeunit(3, "CUST;");

        MergeRun run = ProjectMerger.Run(Project(@base, a, b));

        // Customer changed 1, add-on did not deliver it: unchanged for the add-on, customer's version stays.
        Assert.Equal(MergeOutcome.FromTarget, run.Find(NavObjectType.Codeunit, 1)!.Outcome);
        // Add-on changed 2, customer did not export it: the customer's version is unknown.
        ObjectMerge two = run.Find(NavObjectType.Codeunit, 2)!;
        Assert.Equal(MergeOutcome.NeedsExport, two.Outcome);
        Assert.Equal(SourceRole.B, Assert.Single(two.Needs).Role);
        // Both changed 3: normal merge.
        Assert.Equal(MergeOutcome.Conflict, run.Find(NavObjectType.Codeunit, 3)!.Outcome);
        // Add-on changed standard codeunit 80 that neither base nor customer export contains.
        ObjectMerge eighty = run.Find(NavObjectType.Codeunit, 80)!;
        Assert.Equal(MergeOutcome.NeedsExport, eighty.Outcome);
        Assert.Equal([SourceRole.Base, SourceRole.B], eighty.Needs.Select(n => n.Role));
        // A genuinely new add-on object is inserted.
        Assert.Equal(MergeOutcome.Inserted, run.Find(NavObjectType.Codeunit, 6175300)!.Outcome);
        Assert.Equal(3, run.Needs.Count());
    }

    [Fact]
    public void Supplementary_exports_are_added_to_a_role_and_resolve_the_need()
    {
        Workspace ws = Project(
            Codeunit(2, "EXIT;"),
            Codeunit(2, "ADDON;", "NAVW19.00,CDO5.00"),
            Codeunit(9, "OTHER;"));
        Assert.Equal(MergeOutcome.NeedsExport, ProjectMerger.Run(ws).Find(NavObjectType.Codeunit, 2)!.Outcome);

        // The user exports codeunit 2 from the customer database and adds the file.
        string extra = Path.Combine(_dir, "b-extra.txt");
        File.WriteAllBytes(extra, Encodings.Nav.GetBytes(Codeunit(2, "EXIT;")));
        ws.AddExport(SourceRole.B, extra);

        Assert.Equal(MergeOutcome.FromOther, ProjectMerger.Run(ws).Find(NavObjectType.Codeunit, 2)!.Outcome);
        MergeProject reloaded = MergeProject.Load(ws.Project!.FilePath!);
        Assert.Contains(extra, reloaded.Source(SourceRole.B)!.AdditionalPaths);
    }

    [Fact]
    public void Export_request_lists_filters_per_source_and_type()
    {
        string a = Codeunit(80, "A;", "NAVW19.00,CDO5.00") + Codeunit(81, "A;", "NAVW19.00,CDO5.00") + Codeunit(82, "A;", "NAVW19.00,CDO5.00")
                   + Codeunit(90, "A;", "NAVW19.00,CDO5.00");
        MergeRun run = ProjectMerger.Run(Project(Codeunit(1, "EXIT;"), a, Codeunit(1, "EXIT;"), p =>
        {
            p.Sources.First(x => x.Role == SourceRole.B).Label = "Customer DB";
            p.FinSql = new FinSqlTarget { Server = "SQL01", Database = "CUST" };
        }));

        List<ExportRequest> requests = ExportRequests.Build(run);
        ExportRequest customer = requests.Single(r => r.Role == SourceRole.B);
        Assert.Equal("80..82|90", customer.Filters[NavObjectType.Codeunit]);
        string text = ExportRequests.Format(run, requests);
        Assert.Contains("Customer DB", text);
        Assert.Contains("Codeunit", text);
        Assert.Contains("80..82|90", text);
        Assert.Contains("filter=\"Type=Codeunit;ID=80..82|90\"", text);
        Assert.Equal("1|3..5|7", ExportRequests.Compress([7, 1, 3, 4, 5]));
    }

    [Fact]
    public void Import_check_reports_blockers_and_gives_import_steps()
    {
        string a = Codeunit(2, "ADDON;", "NAVW19.00,CDO5.00") + Codeunit(3, "A3;") + Codeunit(6175300, "Mgt@1000 : Codeunit 6175399;", "CDO5.00");
        string b = Codeunit(3, "B3;") + Codeunit(5, "EXIT;");
        MergeRun run = ProjectMerger.Run(Project(Codeunit(2, "EXIT;") + Codeunit(3, "EXIT;"), a, b));

        ImportCheckResult check = ImportCheck.Run(run);
        Assert.True(check.HasErrors);
        Assert.Contains(check.Items, i => i.Severity == CheckSeverity.Error && i.Message.StartsWith("Open conflict"));
        Assert.Contains(check.Items, i => i.Severity == CheckSeverity.Error && i.Message.StartsWith("Needs an export from B"));
        Assert.Contains(check.Items, i => i.Severity == CheckSeverity.Info && i.Object == "Codeunit 6175399");
        Assert.Contains("Codeunit  ID filter: 6175300", check.Instructions); // conflict keeps the target version: not changed
    }

    [Theory]
    [InlineData("BEGIN\r\n  IF x THEN BEGIN\r\n    y;\r\n  END;\r\nEND;", 0)]
    [InlineData("BEGIN\r\n  CASE x OF\r\n    1: y;\r\n  END;\r\nEND;", 0)]
    [InlineData("BEGIN\r\n  MESSAGE('END of BEGIN'); // END\r\n  { END END }\r\nEND;", 0)]
    [InlineData("BEGIN\r\n  MESSAGE('Don''t END');\r\nEND;", 0)]
    [InlineData("BEGIN\r\n  IF x THEN BEGIN\r\n    y;\r\nEND;", 1)]
    [InlineData("BEGIN\r\n  \"Begin Date\" := 0D;\r\nEND;\r\nEND;", -1)]
    public void Block_balance_ignores_strings_comments_and_quoted_names(string code, int expected)
        => Assert.Equal(expected, ImportCheck.BlockBalance(code));

    [Fact]
    public void Mcp_export_tools_ask_for_missing_objects_and_accept_the_file()
    {
        Workspace ws = Project(Codeunit(2, "EXIT;"), Codeunit(2, "ADDON;", "NAVW19.00,CDO5.00"), Codeunit(9, "X;"));
        var tools = new NavObjectViewer.Mcp.NavTools(ws);

        Assert.Contains("Exports needed: 1", tools.MergeProjectTool());
        string request = tools.GetExportRequests();
        Assert.Contains("Codeunit  ID filter: 2", request);
        Assert.Contains("changed by A, not in the export of B", request);

        string extra = Path.Combine(_dir, "cu2.txt");
        File.WriteAllBytes(extra, Encodings.Nav.GetBytes(Codeunit(2, "EXIT;")));
        Assert.Contains("No more exports needed.", tools.AddExport("b", extra));
        Assert.Contains("Pre-import check passed.", tools.CheckImport());
    }

    [Fact]
    public void Mcp_merge_tools_report_outcomes_and_conflict_diffs()
    {
        Workspace ws = Project(
            Page("NAVW19.00"),
            Page("NAVW19.00", AddonAction, Body((3, "AddonVersion;"))),
            Page("NAVW19.00", CustomerAction, Body((3, "CustomerVersion;"))));
        var tools = new NavObjectViewer.Mcp.NavTools(ws);

        string summary = tools.MergeProjectTool();
        Assert.Contains("Conflict", summary);
        Assert.Contains("Page 21 Customer Card: BothChanged CODE/Check@1", summary);

        Assert.Contains("Conflict   Page 21", tools.ListMergeObjects("Conflict"));

        string conflicts = tools.GetMergeConflicts("PAG", 21);
        Assert.Contains("+       CustomerVersion;", conflicts);
        Assert.Contains("+       AddonVersion;", conflicts);
    }

    [Fact]
    public void Changed_only_export_skips_objects_equal_to_the_target()
    {
        MergeRun run = ProjectMerger.Run(Project(
            Codeunit(1, "EXIT;") + Codeunit(2, "EXIT;"),
            Codeunit(1, "EXIT;") + Codeunit(2, "ADDON;"),
            Codeunit(1, "CUST;") + Codeunit(2, "EXIT;")));

        string file = Path.Combine(_dir, "out", "changed-only.txt");
        Assert.Equal(1, MergeOutput.WriteCombined(run, file, changedOnly: true));
        Assert.Equal([2], new ObjectIndexer().IndexFile(file).Select(o => o.Id));
        Assert.Equal(2, MergeOutput.WriteCombined(run, Path.Combine(_dir, "out", "all.txt")));
    }

    [Fact]
    public void Output_writes_importable_objects_and_a_report()
    {
        MergeRun run = ProjectMerger.Run(Project(
            Page("NAVW19.00"),
            Page("NAVW19.00,CDO5.00", AddonAction),
            Page("NAVW19.00,BRR", CustomerAction)));

        string file = Path.Combine(_dir, "out", "merged.txt");
        Assert.Equal(1, MergeOutput.WriteCombined(run, file));
        List<NavObject> written = new ObjectIndexer().IndexFile(file);
        NavObject page = Assert.Single(written);
        Assert.Empty(CalParser.Parse(ObjectReader.ReadBytes(page)).Diagnostics);

        // Changed only: the page differs from the customer DB (B), so it is exported.
        Assert.Equal(1, MergeOutput.WriteCombined(run, Path.Combine(_dir, "out", "changed.txt"), changedOnly: true));

        string report = Path.Combine(_dir, "report.html");
        MergeOutput.WriteReport(run, report);
        Assert.Contains("Merge report", File.ReadAllText(report));
        Assert.Contains("Merged", MergeOutput.Summary(run));
    }
}
