using NavObjectViewer.Core.Customize;
using NavObjectViewer.Core.Merge;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Projects;
using NavObjectViewer.Core.Services;
using Xunit;

namespace NavObjectViewer.Tests;

/// <summary>A customize project over a small synthetic database export, in a temp folder.</summary>
public sealed class CustomizeFixture : IDisposable
{
    public const string TableText = """
        OBJECT Table 50000 Test Item
        {
          OBJECT-PROPERTIES
          {
            Date=01.02.26;
            Time=12:00:00;
            Version List=TEST;
          }
          PROPERTIES
          {
          }
          FIELDS
          {
            { 1   ;   ;No.                 ;Code20        }
            { 2   ;   ;Description         ;Text50        }
          }
          KEYS
          {
            {    ;No.                                     ;Clustered=Yes }
          }
          FIELDGROUPS
          {
          }
          CODE
          {

            PROCEDURE CheckSomething@1();
            BEGIN
              TESTFIELD(Description);
            END;

            BEGIN
            END.
          }
        }
        """;

    public const string CodeunitText = """
        OBJECT Codeunit 50001 Test Mgt
        {
          OBJECT-PROPERTIES
          {
            Date=01.02.26;
            Time=12:00:00;
            Version List=TEST;
          }
          PROPERTIES
          {
            OnRun=BEGIN
                  END;

          }
          CODE
          {

            PROCEDURE DoIt@1();
            VAR
              Item@1000 : Record 50000;
            BEGIN
              Item.GET('X');
              MESSAGE(Item.Description);
            END;

            BEGIN
            END.
          }
        }
        """;

    public string Directory { get; } = Path.Combine(Path.GetTempPath(), "navcust-" + Guid.NewGuid().ToString("N"));
    public string ProjectFile => Path.Combine(Directory, "test.navmerge");
    public Workspace Workspace { get; } = new();
    public ChangeSession Session => Workspace.Changes;

    public CustomizeFixture()
    {
        System.IO.Directory.CreateDirectory(Directory);
        File.WriteAllBytes(Path.Combine(Directory, "db.txt"), Encodings.Nav.GetBytes(TextEdits.Crlf(TableText + "\n" + CodeunitText + "\n")));
        var project = new MergeProject
        {
            Name = "Test",
            Kind = ProjectKind.Customize,
            Sources = [new ProjectSource { Role = SourceRole.B, Label = "db", Path = "db.txt", Complete = true }],
            Rules = new ProjectRules { IdRangesB = ["50000..50099"], VersionTag = "NOV1.0" },
        };
        project.Save(ProjectFile);
        Workspace.OpenProject(ProjectFile);
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(Directory, recursive: true); } catch { /* best effort */ }
    }
}

public class CustomizeTests : IDisposable
{
    private readonly CustomizeFixture _f = new();
    private ChangeSession S => _f.Session;

    public void Dispose() => _f.Dispose();

    private ObjectChange EditCodeunit(string oldText, string newText)
        => S.EditText(NavObjectType.Codeunit, 50001, oldText, newText, "test edit", "test");

    private static string Errors(ObjectChange c)
        => string.Join("\n", c.Check!.Items.Where(i => i.Severity == CheckSeverity.Error).Select(i => i.Message));

    [Fact]
    public void Valid_edit_is_pending_checked_and_can_be_accepted()
    {
        ObjectChange c = EditCodeunit("MESSAGE(Item.Description);", "MESSAGE(Item.\"No.\");");

        Assert.Equal(ChangeStatus.Pending, c.Status);
        Assert.True(c.Check!.IsValid, c.Check.Format());
        Assert.False(c.IsNew);
        Assert.Equal("Test Mgt", c.Name);

        S.Accept(NavObjectType.Codeunit, 50001);
        Assert.Equal(ChangeStatus.Accepted, c.Status);
        Assert.Equal(c.Text, c.AcceptedText);
    }

    [Fact]
    public void Unknown_field_on_a_record_is_an_error_and_blocks_accept_unless_forced()
    {
        ObjectChange c = EditCodeunit("MESSAGE(Item.Description);", "Item.FooBar := 1;");

        Assert.False(c.Check!.IsValid);
        Assert.Contains("FooBar", Errors(c));
        Assert.Throws<ChangeException>(() => S.Accept(NavObjectType.Codeunit, 50001));

        S.Accept(NavObjectType.Codeunit, 50001, force: true);
        Assert.Equal(ChangeStatus.Accepted, c.Status);
    }

    [Fact]
    public void Misspelled_field_in_the_tables_own_code_is_an_error()
    {
        ObjectChange c = S.EditText(NavObjectType.Table, 50000, "TESTFIELD(Description);", "IF Descriptio = '' THEN;", "typo", "test");

        Assert.Contains("Descriptio", Errors(c));
    }

    [Fact]
    public void Adding_the_field_to_the_table_makes_a_dependent_change_valid()
    {
        ObjectChange cu = EditCodeunit("MESSAGE(Item.Description);", "MESSAGE(Item.Color);");
        Assert.Contains("Color", Errors(cu));

        S.InsertPart(NavObjectType.Table, 50000, ["FIELDS"], "    { 3   ;   ;Color               ;Code10        }", "new field", "test");

        Assert.True(cu.Check!.IsValid, cu.Check.Format());
        Assert.True(S.Find(NavObjectType.Table, 50000)!.Check!.IsValid);
    }

    [Fact]
    public void Duplicate_variable_is_an_error()
    {
        ObjectChange c = EditCodeunit("      Item@1000 : Record 50000;", "      Item@1000 : Record 50000;\r\n      Item@1001 : Record 50000;");

        Assert.False(c.Check!.IsValid, c.Check.Format());
    }

    [Fact]
    public void Unbalanced_begin_end_is_an_error()
    {
        ObjectChange c = EditCodeunit("Item.GET('X');", "IF Item.GET('X') THEN BEGIN");

        Assert.False(c.Check!.IsValid);
    }

    [Fact]
    public void Duplicate_field_number_is_an_error()
    {
        ObjectChange c = S.InsertPart(NavObjectType.Table, 50000, ["FIELDS"], "    { 2   ;   ;Other               ;Code10        }", "dup", "test");

        Assert.False(c.Check!.IsValid, c.Check.Format());
    }

    [Fact]
    public void Characters_outside_cp850_are_an_error()
    {
        ObjectChange c = EditCodeunit("MESSAGE(Item.Description);", "MESSAGE('€');");

        Assert.False(c.Check!.IsValid, c.Check.Format());
    }

    [Fact]
    public void Reject_returns_to_the_accepted_text_and_revert_removes_the_change()
    {
        ObjectChange c = EditCodeunit("MESSAGE(Item.Description);", "MESSAGE(Item.\"No.\");");
        S.Accept(NavObjectType.Codeunit, 50001);
        string accepted = c.Text;

        EditCodeunit("MESSAGE(Item.\"No.\");", "MESSAGE('later');");
        Assert.Equal(ChangeStatus.Pending, c.Status);

        S.Reject(NavObjectType.Codeunit, 50001);
        Assert.Equal(accepted, c.Text);
        Assert.Equal(ChangeStatus.Accepted, c.Status);

        Assert.True(S.Revert(NavObjectType.Codeunit, 50001));
        Assert.Empty(S.Changes);
    }

    [Fact]
    public void Editing_back_to_the_export_removes_the_change()
    {
        EditCodeunit("MESSAGE(Item.Description);", "MESSAGE(Item.\"No.\");");
        EditCodeunit("MESSAGE(Item.\"No.\");", "MESSAGE(Item.Description);");

        Assert.Empty(S.Changes);
    }

    [Fact]
    public void Edits_that_match_nothing_or_change_nothing_are_refused()
    {
        Assert.Throws<ChangeException>(() => EditCodeunit("NotThere();", "X();"));
        EditCodeunit("MESSAGE(Item.Description);", "MESSAGE(Item.\"No.\");");
        Assert.Throws<ChangeException>(() => EditCodeunit("MESSAGE(Item.\"No.\");", "MESSAGE(Item.\"No.\");"));
    }

    [Fact]
    public void New_objects_are_created_and_existing_numbers_refused()
    {
        string text = CustomizeFixture.CodeunitText.Replace("50001 Test Mgt", "50002 New Mgt");
        ObjectChange c = S.CreateObject(text, "new", "test");

        Assert.True(c.IsNew);
        Assert.True(c.Check!.IsValid, c.Check.Format());
        Assert.Throws<ChangeException>(() => S.CreateObject(CustomizeFixture.CodeunitText, "dup", "test"));

        List<int> free = S.FreeIds(NavObjectType.Codeunit, 2);
        Assert.Equal([50000, 50003], free);
    }

    [Theory]
    [InlineData(NavObjectType.Table)]
    [InlineData(NavObjectType.Page)]
    [InlineData(NavObjectType.Codeunit)]
    [InlineData(NavObjectType.Report)]
    public void Templates_parse_and_pass_the_checks(NavObjectType type)
    {
        int id = S.FreeIds(type, 1)[0];
        ObjectChange c = S.CreateObject(Templates.NewObject(type, id, "NOV New Thing"), "template", "test");

        Assert.True(c.Check!.IsValid, c.Check.Format());
        Assert.Equal("NOV New Thing", c.Name);
        Assert.Empty(TextEdits.Parse(c.Text).Diagnostics);
    }

    [Fact]
    public void Changes_are_saved_with_the_project()
    {
        EditCodeunit("MESSAGE(Item.Description);", "MESSAGE(Item.\"No.\");");
        S.Accept(NavObjectType.Codeunit, 50001);

        MergeProject reloaded = MergeProject.Load(_f.ProjectFile);
        ObjectChange c = Assert.Single(reloaded.Changes);
        Assert.Equal(ChangeStatus.Accepted, c.Status);
        Assert.Contains("MESSAGE(Item.\"No.\");", c.AcceptedText);
        Assert.Equal("test edit", Assert.Single(c.Edits).Description);
    }

    [Fact]
    public void Output_stamps_date_time_modified_and_version_tag()
    {
        ObjectChange c = EditCodeunit("MESSAGE(Item.Description);", "MESSAGE(Item.\"No.\");");
        S.Accept(NavObjectType.Codeunit, 50001);

        string text = ChangeOutput.Prepare(c, S.Rules, new DateTime(2026, 12, 3, 14, 5, 6));

        Assert.Contains("    Date=03.12.26;\r\n    Time=14:05:06;\r\n    Modified=Yes;\r\n    Version List=TEST,NOV1.0;\r\n", text);
        Assert.Contains("MESSAGE(Item.\"No.\");", text);

        string file = Path.Combine(_f.Directory, "out.txt");
        Assert.Equal(1, ChangeOutput.WriteCombined(S.Changes, file, S.Rules, DateTime.Now));
        Assert.StartsWith("OBJECT Codeunit 50001 Test Mgt", Encodings.Nav.GetString(File.ReadAllBytes(file)));
    }

    [Fact]
    public void Pending_changes_are_not_exported_by_default()
    {
        EditCodeunit("MESSAGE(Item.Description);", "MESSAGE(Item.\"No.\");");

        Assert.Empty(ChangeOutput.Select(S.Changes));
        Assert.Single(ChangeOutput.Select(S.Changes, includePending: true));
    }
}

public class TextEditsTests
{
    private const string Text = "A\r\n  IF X THEN\r\n    Y;\r\n  IF X THEN\r\n    Z;\r\n";

    [Fact]
    public void Ambiguous_replacement_is_refused()
        => Assert.Throws<ChangeException>(() => TextEdits.ReplaceUnique(Text, "IF X THEN", "IF Q THEN", "obj"));

    [Fact]
    public void Replacement_tolerates_different_indentation()
    {
        string result = TextEdits.ReplaceUnique(Text, "IF X THEN\n Y;", "  IF X THEN\r\n    W;", "obj");
        Assert.Contains("    W;", result);
        Assert.Contains("    Z;", result);
    }

    [Fact]
    public void Line_numbers_from_tool_output_are_stripped()
        => Assert.Equal("  A\r\n  B", TextEdits.StripLineNumbers("  1:   A\r\n 12:   B"));

    [Fact]
    public void Replace_part_swaps_a_procedure()
    {
        string table = TextEdits.Normalize(TextEdits.Crlf(CustomizeFixture.TableText));
        string result = TextEdits.ReplacePart(table, ["CODE", "CheckSomething"],
            "    PROCEDURE CheckSomething@1();\r\n    BEGIN\r\n      TESTFIELD(\"No.\");\r\n    END;\r\n", "t");
        Assert.Contains("TESTFIELD(\"No.\");", result);
        Assert.DoesNotContain("TESTFIELD(Description);", result);
        Assert.Contains("    END;\r\n\r\n    BEGIN\r\n    END.", result);
    }

    [Fact]
    public void Unknown_part_lists_what_exists()
    {
        string table = TextEdits.Normalize(TextEdits.Crlf(CustomizeFixture.TableText));
        var e = Assert.Throws<ChangeException>(() => TextEdits.ReplacePart(table, ["CODE", "Nope"], "x", "t"));
        Assert.Contains("CheckSomething", e.Message);
    }
}

public class FinSqlTests
{
    [Fact]
    public void Real_finsql_log_is_parsed_with_the_offending_name()
    {
        const string log = "[23462397] You have specified an unknown variable.\r\rDescriptio\r\rDefine the variable under 'Global C/AL symbols'. -- Object: Table 50990 NOV Test Table\r\n";

        CompileError e = Assert.Single(CompileLog.Parse(log));
        Assert.Equal(NavObjectType.Table, e.Type);
        Assert.Equal(50990, e.Id);
        Assert.Equal("NOV Test Table", e.ObjectName);
        Assert.Equal("Descriptio", e.Token);
        Assert.StartsWith("You have specified an unknown variable.", e.Message);
    }

    [Fact]
    public void Success_message_is_no_error()
        => Assert.Empty(CompileLog.Parse("[0] The command completed successfully in '0' seconds.\r\n"));

    [Fact]
    public void Pasted_dialog_text_falls_back_to_the_selected_change()
    {
        var change = new ObjectChange { Type = NavObjectType.Codeunit, Id = 50001, Name = "Test Mgt" };
        CompileError? e = CompileLog.ParsePasted("You have specified an unknown variable.\r\n\r\nFooBar\r\n\r\nDefine the variable.", change);

        Assert.NotNull(e);
        Assert.Equal(50001, e.Id);
        Assert.Equal("FooBar", e.Token);
    }

    [Fact]
    public void Arguments_name_the_database_filter_and_no_schema_sync()
    {
        var finsql = new FinSql("finsql.exe", new FinSqlTarget { Server = @".\SQL", Database = "NOV Test", NtAuthentication = true });

        string import = finsql.ImportArguments(@"C:\x\in.txt", @"C:\x\log.txt");
        Assert.Contains("command=importobjects", import);
        Assert.Contains("servername=.\\SQL, database=\"NOV Test\", ntauthentication=yes", import);
        Assert.Contains("synchronizeschemachanges=no", import);
        Assert.Contains("importaction=overwrite", import);

        string compile = finsql.CompileArguments(NavObjectType.Codeunit, [50001, 50002, 50003, 50010], @"C:\x\c.log");
        Assert.Contains("filter=\"Type=Codeunit;ID=50001..50003|50010\"", compile);
    }
}
