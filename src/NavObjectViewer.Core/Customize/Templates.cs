using System.Globalization;
using NavObjectViewer.Core.Models;

namespace NavObjectViewer.Core.Customize;

/// <summary>Empty objects in C/SIDE export format, as starting points for new objects.</summary>
public static class Templates
{
    public static readonly NavObjectType[] Types = [NavObjectType.Table, NavObjectType.Page, NavObjectType.Codeunit, NavObjectType.Report];

    public static string NewObject(NavObjectType type, int id, string name)
    {
        string header = $$"""
            OBJECT {{type}} {{id}} {{name.Trim()}}
            {
              OBJECT-PROPERTIES
              {
                Date={{DateTime.Now.ToString("dd.MM.yy", CultureInfo.InvariantCulture)}};
                Time={{DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}};
                Version List=;
              }
            """;
        string body = type switch
        {
            NavObjectType.Table => """
                  PROPERTIES
                  {
                  }
                  FIELDS
                  {
                    { 1   ;   ;Code                ;Code20        }
                  }
                  KEYS
                  {
                    {    ;Code                                    ;Clustered=Yes }
                  }
                  FIELDGROUPS
                  {
                  }
                  CODE
                  {

                    BEGIN
                    END.
                  }
                }
                """,
            NavObjectType.Page => """
                  PROPERTIES
                  {
                    PageType=Card;
                  }
                  CONTROLS
                  {
                    { 1   ;0   ;Container ;
                                ContainerType=ContentArea }

                  }
                  CODE
                  {

                    BEGIN
                    END.
                  }
                }
                """,
            NavObjectType.Codeunit => """
                  PROPERTIES
                  {
                    OnRun=BEGIN
                          END;

                  }
                  CODE
                  {

                    BEGIN
                    END.
                  }
                }
                """,
            NavObjectType.Report => """
                  PROPERTIES
                  {
                  }
                  DATASET
                  {
                  }
                  REQUESTPAGE
                  {
                    PROPERTIES
                    {
                    }
                    CONTROLS
                    {
                    }
                  }
                  LABELS
                  {
                  }
                  CODE
                  {

                    BEGIN
                    END.
                  }
                  RDLDATA
                  {
                  }
                }
                """,
            _ => throw new ChangeException($"New {type} objects are not supported; ask the assistant to create one with create_object."),
        };
        return TextEdits.Normalize(TextEdits.Crlf(header + "\n" + body));
    }
}
