using System.Diagnostics;
using NavObjectViewer.Core.Model;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Services;
using Xunit;
using Xunit.Abstractions;

namespace NavObjectViewer.Tests;

/// <summary>
/// Round-trips every object of real exports through the parser. Real exports are
/// customer code and never live in the repo: point NAVOBJ_CORPUS at one or more
/// files or folders (separated by ';'). Without it the test does nothing.
/// </summary>
public class CorpusRoundTripTests(ITestOutputHelper output)
{
    [Fact]
    public void Every_object_in_the_corpus_round_trips_byte_exact_without_unparsed_nodes()
    {
        string? corpus = Environment.GetEnvironmentVariable("NAVOBJ_CORPUS");
        if (string.IsNullOrWhiteSpace(corpus))
        {
            output.WriteLine("NAVOBJ_CORPUS not set — corpus round-trip skipped.");
            return;
        }

        var files = corpus.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .SelectMany(p => Directory.Exists(p)
                ? Directory.EnumerateFiles(p, "*.txt", SearchOption.AllDirectories)
                : [p])
            .ToList();

        var failures = new List<string>();
        int objects = 0;
        long bytes = 0;
        var sw = Stopwatch.StartNew();
        var indexer = new ObjectIndexer();

        foreach (string file in files)
        {
            foreach (NavObject obj in indexer.IndexFile(file))
            {
                byte[] raw = ObjectReader.ReadBytes(obj);
                CalObject parsed = CalParser.Parse(raw);
                objects++;
                bytes += raw.Length;

                if (!parsed.Serialize().AsSpan().SequenceEqual(raw))
                    failures.Add($"{file} | {obj}: serialized bytes differ");

                int end = raw.Length;
                while (end > 0 && (raw[end - 1] == '\r' || raw[end - 1] == '\n'))
                    end--;
                if (Convert.ToHexString(System.IO.Hashing.XxHash128.Hash(raw.AsSpan(0, end))) != obj.ContentHash)
                    failures.Add($"{file} | {obj}: ContentHash does not match exported bytes");

                foreach (CalDiagnostic d in parsed.Diagnostics)
                    failures.Add($"{file} | {obj} line {d.Line}: {d.Message}");
            }
        }

        output.WriteLine($"{files.Count} files, {objects} objects, {bytes / 1048576.0:F1} MB in {sw.Elapsed.TotalSeconds:F1} s");
        foreach (string f in failures.Take(50))
            output.WriteLine(f);

        Assert.True(failures.Count == 0, $"{failures.Count} problems:\n" + string.Join('\n', failures.Take(50)));
    }

    /// <summary>Real, compiling code must never trip the proposal check's duplicate-declaration rule.</summary>
    [Fact]
    public void Declarations_in_real_code_are_never_reported_as_duplicates()
    {
        string? corpus = Environment.GetEnvironmentVariable("NAVOBJ_CORPUS");
        if (string.IsNullOrWhiteSpace(corpus))
            return;
        var files = corpus.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .SelectMany(p => Directory.Exists(p) ? Directory.EnumerateFiles(p, "*.txt", SearchOption.AllDirectories) : [p]).ToList();
        var hits = new List<string>();
        int blocks = 0;
        var indexer = new ObjectIndexer();
        foreach (string file in files)
            foreach (NavObject obj in indexer.IndexFile(file))
            {
                CalObject parsed = CalParser.Parse(ObjectReader.ReadBytes(obj));
                foreach (CalNode n in parsed.Root.Descendants().Where(n => n.Kind is CalNodeKind.Procedure or CalNodeKind.Variables))
                {
                    blocks++;
                    List<string> d = NavObjectViewer.Core.Merge.ProposalCheck.Duplicates(parsed.GetText(n));
                    if (d.Count > 0)
                        hits.Add($"{Path.GetFileName(file)} | {obj.Type} {obj.Id} {n.Path}: {string.Join(", ", d)}");
                }
            }
        output.WriteLine($"{blocks} declaration blocks, {hits.Count} reported");
        foreach (string h in hits.Take(40))
            output.WriteLine(h);
        Assert.Empty(hits);
    }
}
