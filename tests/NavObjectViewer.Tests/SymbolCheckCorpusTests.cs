using NavObjectViewer.Core.Customize;
using NavObjectViewer.Core.Merge;
using NavObjectViewer.Core.Model;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Projects;
using NavObjectViewer.Core.Services;
using Xunit;
using Xunit.Abstractions;

namespace NavObjectViewer.Tests;

/// <summary>
/// Runs the change checks on every object of a complete export of a database that compiles
/// (NAVOBJ_COMPILED, e.g. all objects of a CRONUS database; skipped when unset), treating every
/// line as changed. Compiling code must not produce check errors: each one is a false alarm that
/// would block a person from accepting a correct change.
/// </summary>
public class SymbolCheckCorpusTests(ITestOutputHelper output)
{
    private sealed class SourceContext(ExportSource source) : IChangeContext
    {
        private readonly Dictionary<(NavObjectType, int), ObjectSymbols?> _cache = [];

        public ObjectSymbols? Symbols(NavObjectType type, int id)
        {
            if (!_cache.TryGetValue((type, id), out ObjectSymbols? s))
                _cache[(type, id)] = s = source.Find(type, id) is { } o ? ObjectSymbols.From(source.Parse(o)) : null;
            return s;
        }

        public bool Exists(NavObjectType type, int id) => source.Find(type, id) is not null;
        public bool InExports(NavObjectType type, int id) => Exists(type, id);
        public string? DatabaseHash(NavObjectType type, int id) => null;
        public ProjectRules Rules { get; } = new();
    }

    [Fact]
    public void Compiling_code_passes_the_change_checks_as_if_every_line_were_new()
    {
        string? path = Environment.GetEnvironmentVariable("NAVOBJ_COMPILED");
        if (string.IsNullOrWhiteSpace(path))
            return;

        ExportSource source = ExportSource.Load("db", path);
        var context = new SourceContext(source);
        int objects = 0, errors = 0, warnings = 0;
        var byMessage = new Dictionary<string, int>();
        var warningKinds = new Dictionary<string, int>();
        var samples = new List<string>();
        foreach (NavObject o in source.Objects.Where(o => o.Type is NavObjectType.Table or NavObjectType.Page or NavObjectType.Codeunit or NavObjectType.Report))
        {
            objects++;
            var change = new ObjectChange { Type = o.Type, Id = o.Id, IsNew = true, Text = TextEdits.Normalize(ObjectReader.ReadText(o)) };
            ProposalCheckResult result = ChangeCheck.Run(change, null, context);
            foreach (CheckItem i in result.Items)
            {
                if (i.Severity == CheckSeverity.Warning)
                {
                    warnings++;
                    string wkind = System.Text.RegularExpressions.Regex.Replace(i.Message, @"""[^""]*""|\d+", "#");
                    warningKinds[wkind[..Math.Min(wkind.Length, 100)]] = warningKinds.GetValueOrDefault(wkind[..Math.Min(wkind.Length, 100)]) + 1;
                }
                if (i.Severity != CheckSeverity.Error)
                    continue;
                errors++;
                string kind = System.Text.RegularExpressions.Regex.Replace(i.Message, @"""[^""]*""|\d+", "#");
                byMessage[kind] = byMessage.GetValueOrDefault(kind) + 1;
                if (samples.Count < 80)
                {
                    var line = System.Text.RegularExpressions.Regex.Match(i.Message, @"^Line (\d+):");
                    string code = line.Success ? change.Text.Split("\r\n")[int.Parse(line.Groups[1].Value) - 1].Trim() : "";
                    samples.Add($"{o.Type} {o.Id}: {i.Message[..Math.Min(i.Message.Length, 90)]}  >>  {code}");
                }
            }
        }

        output.WriteLine($"{objects} objects, {errors} errors, {warnings} warnings");
        foreach (var (kind, count) in byMessage.OrderByDescending(k => k.Value).Take(20))
            output.WriteLine($"{count,6}  {kind}");
        foreach (var (kind, count) in warningKinds.OrderByDescending(k => k.Value).Take(10))
            output.WriteLine($"{count,6}  warning: {kind}");
        foreach (string s in samples)
            output.WriteLine(s);
        Assert.Equal(0, errors);
    }
}
