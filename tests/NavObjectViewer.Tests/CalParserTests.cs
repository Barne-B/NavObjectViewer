using NavObjectViewer.Core.Model;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Services;
using Xunit;

namespace NavObjectViewer.Tests;

public class CalParserTests
{
    private static byte[] Bytes(params string[] lines) => Encodings.Nav.GetBytes(string.Join("\r\n", lines) + "\r\n");

    private static CalObject ParseRoundTrip(byte[] bytes)
    {
        CalObject obj = CalParser.Parse(bytes);
        Assert.Equal(bytes, obj.Serialize());
        Assert.Empty(obj.Diagnostics);
        return obj;
    }

    private static readonly string[] Table =
    [
        "OBJECT Table 50000 Lieferfenster",
        "{",
        "  OBJECT-PROPERTIES",
        "  {",
        "    Date=24.03.19;",
        "    Version List=NAVW114.00,ABC1.00;",
        "  }",
        "  PROPERTIES",
        "  {",
        "    OnDelete=BEGIN",
        "               TESTFIELD(\"No.\");",
        "             END;",
        "",
        "    CaptionML=[DEU=Fälligkeit;",
        "               ENU=Due Date];",
        "  }",
        "  FIELDS",
        "  {",
        "    { 1   ;   ;No.                 ;Code20        ;CaptionML=[DEU=Nr.;",
        "                                                              ENU=No.];",
        "                                                   NotBlank=Yes }",
        "    { 10  ;   ;Country/Region Code ;Code10        ;TableRelation=Country/Region;",
        "                                                   OnValidate=BEGIN",
        "                                                                { a comment with } braces }",
        "                                                              END;",
        "",
        "                                                    }",
        "  }",
        "  KEYS",
        "  {",
        "    {    ;No.                                     ;Clustered=Yes }",
        "    {    ;Country/Region Code,No.                  }",
        "  }",
        "  FIELDGROUPS",
        "  {",
        "    { 1   ;DropDown            ;No.                                     }",
        "  }",
        "  CODE",
        "  {",
        "    VAR",
        "      Text000@1000 : TextConst 'DEU=Sehr langer Text;ENU=Very long text",
        "    ;NLD=Wrapped continuation';",
        "      Cust@1001 : Record 18;",
        "",
        "    PROCEDURE PostLines@1(VAR Rec@1000 : Record 36);",
        "    VAR",
        "      Line@1001 : Record 37;",
        "    BEGIN",
        "      IF Line.FINDSET THEN",
        "        REPEAT",
        "        UNTIL Line.NEXT = 0;",
        "    END;",
        "",
        "    [Integration]",
        "    LOCAL PROCEDURE \">>ABC Functions\"@5();",
        "    BEGIN",
        "    END;",
        "",
        "    [EventSubscriber(Table,18,OnAfterInsertEvent)]",
        "    LOCAL PROCEDURE OnAfterInsertCustomer@6(VAR Rec@1000 : Record 18);",
        "    BEGIN",
        "    END;",
        "",
        "    EVENT ReportForNav@5000::OnInit@5002();",
        "    BEGIN",
        "    END;",
        "",
        "    BEGIN    {",
        "      #01 ABC added Lieferfenster",
        "    }",
        "    END.",
        "  }",
        "}",
        "",
    ];

    [Fact]
    public void Parses_table_sections_elements_and_code_members()
    {
        CalObject obj = ParseRoundTrip(Bytes(Table));

        Assert.Equal(NavObjectType.Table, obj.Type);
        Assert.Equal(50000, obj.Id);
        Assert.Equal("Lieferfenster", obj.Name);
        Assert.Equal(["OBJECT-PROPERTIES", "PROPERTIES", "FIELDS", "KEYS", "FIELDGROUPS", "CODE"],
            obj.Root.Children.Where(c => c.Kind == CalNodeKind.Section).Select(c => c.Key));

        Assert.Equal(["Date", "Version List"], obj.Section("OBJECT-PROPERTIES")!.Children
            .Where(c => c.Kind == CalNodeKind.Property).Select(c => c.Key));
        Assert.Equal(["OnDelete", "CaptionML"], obj.Section("PROPERTIES")!.Children
            .Where(c => c.Kind == CalNodeKind.Property).Select(c => c.Key));

        CalNode field = obj.Find("FIELDS", "10")!;
        Assert.Equal(10, field.Number);
        Assert.Contains("OnValidate", obj.GetText(field));

        Assert.NotNull(obj.Find("KEYS", "Country/Region Code,No."));
        Assert.NotNull(obj.Find("FIELDGROUPS", "1"));

        CalNode code = obj.Section("CODE")!;
        Assert.Equal(["VAR", "PostLines@1", ">>ABC Functions@5", "OnAfterInsertCustomer@6",
                "EVENT ReportForNav@5000::OnInit@5002", "Documentation"],
            code.Children.Where(c => c.Kind != CalNodeKind.Trivia).Select(c => c.Key));

        Assert.Contains("Wrapped continuation", obj.GetText(code.Child("VAR")!));
        CalNode subscriber = code.Child("OnAfterInsertCustomer@6")!;
        Assert.StartsWith("    [EventSubscriber", obj.GetText(subscriber));
        Assert.Equal(6, subscriber.Number);
        Assert.Equal(">>ABC Functions", code.Child(">>ABC Functions@5")!.Name);
    }

    [Fact]
    public void Parses_page_action_list_as_one_property_and_controls_as_elements()
    {
        CalObject obj = ParseRoundTrip(Bytes(
            "OBJECT Page 50001 Lieferfenster Liste",
            "{",
            "  OBJECT-PROPERTIES",
            "  {",
            "  }",
            "  PROPERTIES",
            "  {",
            "    SourceTable=Table50000;",
            "    ActionList=ACTIONS",
            "    {",
            "      { 1900000004;0 ;ActionContainer;",
            "                      ActionContainerType=ActionItems }",
            "    }",
            "    PageType=List;",
            "  }",
            "  CONTROLS",
            "  {",
            "    { 1900000001;0;Container;",
            "                ContainerType=ContentArea }",
            "",
            "    { 2   ;2   ;Field     ;",
            "                SourceExpr=\"No.\" }",
            "",
            "  }",
            "  CODE",
            "  {",
            "",
            "    BEGIN",
            "    END.",
            "  }",
            "}"));

        Assert.Equal(["SourceTable", "ActionList", "PageType"], obj.Section("PROPERTIES")!.Children
            .Where(c => c.Kind == CalNodeKind.Property).Select(c => c.Key));
        Assert.Equal(["1900000001", "2"], obj.Section("CONTROLS")!.Children
            .Where(c => c.Kind == CalNodeKind.Element).Select(c => c.Key));
    }

    [Fact]
    public void Parses_report_request_page_nested_sections_and_keeps_layout_raw()
    {
        CalObject obj = ParseRoundTrip(Bytes(
            "OBJECT Report 50002 Lieferfenster Druck",
            "{",
            "  OBJECT-PROPERTIES",
            "  {",
            "  }",
            "  PROPERTIES",
            "  {",
            "  }",
            "  DATASET",
            "  {",
            "    { 6640;    ;DataItem;                    ;",
            "               DataItemTable=Table50000 }",
            "",
            "  }",
            "  REQUESTPAGE",
            "  {",
            "    PROPERTIES",
            "    {",
            "    }",
            "    CONTROLS",
            "    {",
            "      { 5   ;0   ;Container ;",
            "                  ContainerType=ContentArea }",
            "",
            "    }",
            "  }",
            "  LABELS",
            "  {",
            "  }",
            "  CODE",
            "  {",
            "",
            "    BEGIN",
            "    END.",
            "  }",
            "  RDLDATA",
            "  {",
            "    <?xml version=\"1.0\" encoding=\"utf-8\"?>",
            "  }",
            "    END_OF_RDLDATA",
            "  }",
            "}"));

        Assert.NotNull(obj.Find("DATASET", "6640"));
        Assert.NotNull(obj.Find("REQUESTPAGE", "CONTROLS", "5"));
        CalNode rdl = obj.Section("RDLDATA")!;
        Assert.Single(rdl.Children, c => c.Kind == CalNodeKind.Raw);
        Assert.Contains("END_OF_RDLDATA", obj.GetText(rdl));
    }

    [Fact]
    public void Menu_nodes_are_keyed_by_guid_and_duplicate_keys_get_a_suffix()
    {
        CalObject obj = ParseRoundTrip(Bytes(
            "OBJECT MenuSuite 1053 Dept - ABC",
            "{",
            "  OBJECT-PROPERTIES",
            "  {",
            "  }",
            "  PROPERTIES",
            "  {",
            "  }",
            "  MENUNODES",
            "  {",
            "    {                ;[{76BD4C35-C0D3-48F9-8010-33E957ADE25A}] ;NextNodeID=[{00000000-0000-0000-0000-000000000000}] }",
            "    { MenuItem       ;[{67B4868F-83DF-46AD-BD1D-F76FF2372014}] ;Name=Templates;",
            "                                                                Visible=Yes }",
            "    { MenuItem       ;[{67B4868F-83DF-46AD-BD1D-F76FF2372014}] ;Name=Copy }",
            "  }",
            "}"));

        Assert.Equal(["[{76BD4C35-C0D3-48F9-8010-33E957ADE25A}]", "[{67B4868F-83DF-46AD-BD1D-F76FF2372014}]",
                "[{67B4868F-83DF-46AD-BD1D-F76FF2372014}]~2"],
            obj.Section("MENUNODES")!.Children.Where(c => c.Kind == CalNodeKind.Element).Select(c => c.Key));
    }

    [Fact]
    public void Lf_only_line_endings_and_missing_final_newline_round_trip()
    {
        byte[] bytes = Encodings.Nav.GetBytes(string.Join("\n", Table).TrimEnd('\n'));
        CalObject obj = ParseRoundTrip(bytes);
        Assert.NotNull(obj.Find("CODE", "PostLines@1"));
    }

    [Fact]
    public void Malformed_input_still_round_trips_and_reports_diagnostics()
    {
        byte[] bytes = Bytes(
            "OBJECT Codeunit 1 Broken",
            "{",
            "  CODE",
            "  {",
            "    PROCEDURE NeverEnds@1();",
            "    BEGIN",
            "  }",
            "}");

        CalObject obj = CalParser.Parse(bytes);
        Assert.Equal(bytes, obj.Serialize());
        Assert.NotEmpty(obj.Diagnostics);
        Assert.Contains(obj.Root.Descendants(), n => n.Kind == CalNodeKind.Unparsed);

        byte[] notAnObject = Bytes("just some text", "{", "}");
        CalObject junk = CalParser.Parse(notAnObject);
        Assert.Equal(notAnObject, junk.Serialize());
        Assert.NotEmpty(junk.Diagnostics);
    }
}
