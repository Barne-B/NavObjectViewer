using NavObjectViewer.Core.Customize;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Projects;
using Xunit;
using Xunit.Abstractions;

namespace NavObjectViewer.Tests;

/// <summary>
/// The compile loop against a real development database: NAVOBJ_FINSQL_DB = "server|database"
/// (a throwaway copy — objects 50995 are imported into it). Skipped when unset or finsql is missing.
/// </summary>
public class FinSqlIntegrationTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Change_that_passes_checks_but_not_the_compiler_is_fixed_and_compiles()
    {
        string? spec = Environment.GetEnvironmentVariable("NAVOBJ_FINSQL_DB");
        if (string.IsNullOrWhiteSpace(spec) || FinSql.Locate(null) is not { } exe)
            return;
        string[] parts = spec.Split('|');
        var target = new FinSqlTarget { Server = parts[0], Database = parts[1], NtAuthentication = true };
        var finsql = new FinSql(exe, target);

        string dir = Path.Combine(Path.GetTempPath(), "nov-finsql-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // The "customer database": an export of Table 18, as the user would provide it.
            string db = Path.Combine(dir, "db.txt");
            FinSqlResult export = await finsql.ExportAsync("Type=Table;ID=18", db);
            Assert.True(export.Success, export.Log);

            var project = new MergeProject
            {
                Name = "Compile loop",
                Kind = ProjectKind.Customize,
                Sources = [new ProjectSource { Role = SourceRole.B, Label = "test db", Path = db }],
                Rules = new ProjectRules { VersionTag = "NOV1.0" },
                FinSql = target,
            };
            string file = Path.Combine(dir, "p.navmerge");
            project.Save(file);
            var ws = new Workspace();
            ws.OpenProject(file);
            ChangeSession s = ws.Changes;

            string text = Templates.NewObject(NavObjectType.Codeunit, 50995, "NOV Compile Loop").Replace(
                "    OnRun=BEGIN\r\n          END;",
                "    OnRun=VAR\r\n            Cust@1000 : Record 18;\r\n            i@1001 : Integer;\r\n          BEGIN\r\n            Cust.GET('10000');\r\n            i := Cust.Name;\r\n          END;");
            ObjectChange c = s.CreateObject(text, "test", "test");
            Assert.True(c.Check!.IsValid, c.Check.Format()); // a type error: only the compiler sees it
            s.Accept(NavObjectType.Codeunit, 50995);

            IReadOnlyList<CompileError> errors = await CompileAsync(finsql, s, dir, "first");
            CompileError e = Assert.Single(errors);
            Assert.Equal(50995, e.Id);
            s.SetCompileErrors(errors);
            output.WriteLine(s.FormatCompileErrors());

            s.EditText(NavObjectType.Codeunit, 50995, "i := Cust.Name;", "i := STRLEN(Cust.Name);", "fix the type error", "test");
            s.Accept(NavObjectType.Codeunit, 50995);
            Assert.Empty(await CompileAsync(finsql, s, dir, "second"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private async Task<IReadOnlyList<CompileError>> CompileAsync(FinSql finsql, ChangeSession s, string dir, string name)
    {
        List<ObjectChange> accepted = ChangeOutput.Select(s.Changes);
        string file = Path.Combine(dir, name + ".txt");
        ChangeOutput.WriteCombined(accepted, file, s.Rules, DateTime.Now);
        IReadOnlyList<FinSqlResult> results = await finsql.ImportAndCompileAsync(file, accepted);
        foreach (FinSqlResult r in results)
            output.WriteLine($"{r.Step}: success={r.Success} exit={r.ExitCode} {r.Log.Trim()}");
        Assert.True(results[0].Success, results[0].Log);
        return results.SelectMany(r => r.Errors).ToList();
    }
}
