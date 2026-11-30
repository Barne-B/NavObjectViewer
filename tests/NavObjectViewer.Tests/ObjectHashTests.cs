using System.IO.Hashing;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Services;
using Xunit;

namespace NavObjectViewer.Tests;

public class ObjectHashTests
{
    private static string[] Codeunit(string date, string version, string body) =>
    [
        "OBJECT Codeunit 50010 Hash Test",
        "{",
        "  OBJECT-PROPERTIES",
        "  {",
        $"    Date={date};",
        "    Time=12:00:00;",
        "    Modified=Yes;",
        $"    Version List={version};",
        "  }",
        "  CODE",
        "  {",
        "    PROCEDURE Run@1();",
        "    BEGIN",
        $"      {body}",
        "    END;",
        "  }",
        "}",
    ];

    private static NavObject IndexSingle(string content)
    {
        string path = Path.Combine(Path.GetTempPath(), "navhash-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            File.WriteAllBytes(path, Encodings.Nav.GetBytes(content));
            return Assert.Single(new ObjectIndexer().IndexFile(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Content_hash_matches_hash_of_the_exported_bytes()
    {
        using var f = SyntheticExport.CreateDefault();
        foreach (NavObject obj in new ObjectIndexer().IndexFile(f.Path))
        {
            byte[] raw = ObjectReader.ReadBytes(obj);
            int end = raw.Length;
            while (end > 0 && (raw[end - 1] == '\r' || raw[end - 1] == '\n'))
                end--;
            Assert.Equal(Convert.ToHexString(XxHash128.Hash(raw.AsSpan(0, end))), obj.ContentHash);
        }
    }

    [Fact]
    public void Compare_hash_ignores_metadata_blank_lines_whitespace_and_line_endings()
    {
        NavObject a = IndexSingle(string.Join("\r\n", Codeunit("01.01.20", "ABC1.00", "MESSAGE('x');")) + "\r\n\r\n");
        string[] changedMeta = Codeunit("05.05.24", "NAVW114.00,ABC1.01", "MESSAGE('x');   ");
        NavObject b = IndexSingle(string.Join("\n", changedMeta.Take(12).Append("").Concat(changedMeta.Skip(12))) + "\n");

        Assert.NotEqual(a.ContentHash, b.ContentHash);
        Assert.Equal(a.CompareHash, b.CompareHash);
    }

    [Fact]
    public void Compare_hash_changes_when_code_changes()
    {
        NavObject a = IndexSingle(string.Join("\r\n", Codeunit("01.01.20", "ABC1.00", "MESSAGE('x');")) + "\r\n");
        NavObject b = IndexSingle(string.Join("\r\n", Codeunit("01.01.20", "ABC1.00", "MESSAGE('y');")) + "\r\n");

        Assert.NotEqual(a.CompareHash, b.CompareHash);
    }

    [Fact]
    public void Trailing_blank_lines_do_not_change_the_content_hash()
    {
        string text = string.Join("\r\n", Codeunit("01.01.20", "ABC1.00", "EXIT;"));
        Assert.Equal(IndexSingle(text).ContentHash, IndexSingle(text + "\r\n\r\n\r\n").ContentHash);
    }
}
