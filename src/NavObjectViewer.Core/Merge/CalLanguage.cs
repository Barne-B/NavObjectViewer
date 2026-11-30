namespace NavObjectViewer.Core.Merge;

/// <summary>Words that belong to C/AL itself (keywords, data types, built-in functions), not to an object.</summary>
public static class CalLanguage
{
    private static readonly HashSet<string> Words = new(StringComparer.OrdinalIgnoreCase)
    {
        // keywords and operators
        "BEGIN", "END", "IF", "THEN", "ELSE", "CASE", "OF", "WHILE", "DO", "REPEAT", "UNTIL", "FOR", "TO", "DOWNTO",
        "WITH", "EXIT", "VAR", "PROCEDURE", "LOCAL", "TRUE", "FALSE", "AND", "OR", "NOT", "XOR", "DIV", "MOD", "IN",
        "TEMPORARY", "EVENT", "ARRAY", "RUNONCLIENT", "WITHEVENTS", "SECURITYFILTERING", "INDATASET",
        // data types
        "Record", "Codeunit", "Page", "Report", "XMLport", "Query", "Table", "Form", "Dataport", "MenuSuite",
        "Integer", "Decimal", "Boolean", "Text", "Code", "Date", "Time", "DateTime", "Duration", "BigInteger", "BigText",
        "Option", "Char", "Byte", "GUID", "RecordID", "RecordRef", "FieldRef", "KeyRef", "Variant", "Action", "BLOB",
        "InStream", "OutStream", "File", "Dialog", "Automation", "DotNet", "TextConst", "DateFormula", "TableFilter",
        "TestPage", "TestRequestPage", "FilterPageBuilder", "Notification", "ExecutionMode", "TransactionType",
        "TextEncoding", "ObjectType", "DefaultLayout", "ReportFormat", "SecurityFilter", "ClientType", "Media", "MediaSet",
        // built-in functions and record methods
        "MESSAGE", "ERROR", "CONFIRM", "STRMENU", "STRSUBSTNO", "FORMAT", "EVALUATE", "COPYSTR", "PADSTR", "STRLEN",
        "MAXSTRLEN", "STRPOS", "DELSTR", "INSSTR", "SELECTSTR", "CONVERTSTR", "DELCHR", "INCSTR", "UPPERCASE", "LOWERCASE",
        "ABS", "ROUND", "POWER", "RANDOM", "RANDOMIZE", "TODAY", "TIME", "WORKDATE", "CREATEDATETIME", "DT2DATE", "DT2TIME",
        "DMY2DATE", "DWY2DATE", "DATE2DMY", "DATE2DWY", "CALCDATE", "NORMALDATE", "CLOSINGDATE", "CURRENTDATETIME",
        "USERID", "COMPANYNAME", "SERIALNUMBER", "GUIALLOWED", "COMMIT", "SLEEP", "CREATEGUID", "ISNULLGUID", "CLEAR",
        "CLEARALL", "CLEARLASTERROR", "GETLASTERRORTEXT", "GETLASTERRORCODE", "GETLASTERRORCALLSTACK", "ISSERVICETIER",
        "HYPERLINK", "SHELL", "EXISTS", "ERASE", "COPYSTREAM", "CODECOVERAGELOG", "ARRAYLEN", "COMPRESSARRAY", "COPYARRAY",
        "SETRANGE", "SETFILTER", "GETFILTER", "GETFILTERS", "GETRANGEMIN", "GETRANGEMAX", "FILTERGROUP", "COPYFILTERS",
        "COPYFILTER", "RESET", "FIND", "FINDFIRST", "FINDLAST", "FINDSET", "NEXT", "GET", "INSERT", "MODIFY", "MODIFYALL",
        "DELETE", "DELETEALL", "RENAME", "INIT", "VALIDATE", "TESTFIELD", "FIELDERROR", "CALCFIELDS", "CALCSUMS", "COUNT",
        "COUNTAPPROX", "ISEMPTY", "LOCKTABLE", "SETCURRENTKEY", "CURRENTKEY", "ASCENDING", "MARK", "MARKEDONLY",
        "CLEARMARKS", "TRANSFERFIELDS", "COPY", "SETRECFILTER", "SETAUTOCALCFIELDS", "TABLECAPTION", "TABLENAME",
        "FIELDCAPTION", "FIELDNAME", "FIELDNO", "RECORDID", "GETPOSITION", "SETPOSITION", "ISTEMPORARY", "CONSISTENT",
        "HASFILTER", "SETPERMISSIONFILTER", "READPERMISSION", "WRITEPERMISSION", "CHANGECOMPANY", "SETSELECTIONFILTER",
        "RUN", "RUNMODAL", "SETTABLEVIEW", "SETRECORD", "GETRECORD", "LOOKUPMODE", "EDITABLE", "UPDATE", "SAVERECORD",
        "CLOSE", "ACTIVATE", "CAPTION", "VISIBLE", "ENABLED", "OBJECT", "CURRPAGE", "CURRREPORT", "CURRFIELDNO",
        "SKIP", "BREAK", "QUIT", "PREVIEW", "PAGENO", "SHOWOUTPUT", "NEWPAGE", "USEREQUESTPAGE", "SAVEASPDF", "SAVEASEXCEL",
        "SAVEASWORD", "OPEN", "UPDATE", "WRITE", "READ", "TEXTMODE", "CREATE", "CREATEINSTREAM", "CREATEOUTSTREAM",
        "WRITETEXT", "READTEXT", "HASVALUE", "IMPORT", "EXPORT", "BINDSUBSCRIPTION", "UNBINDSUBSCRIPTION", "SELECTLATESTVERSION",
        "Rec", "xRec", "CurrFieldNo", "TRANSFERFIELDS", "ISCLEAR", "ISNULL", "GETSUBTEXT", "ADDTEXT", "LENGTH", "TEXTPOS",
        "DATABASE", "SESSION", "SYSTEM", "LOGMESSAGE", "STARTSESSION", "STOPSESSION", "TRY", "TryFunction",
        // attributes and common property names inside code
        "External", "Integration", "Business", "EventSubscriber", "Internal", "Scope", "Normal",
    };

    public static bool IsKnown(string word) => Words.Contains(word);
}
