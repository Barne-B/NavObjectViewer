using NavObjectViewer.Core.Merge;
using NavObjectViewer.Core.Projects;
using Xunit;
using Xunit.Abstractions;

namespace NavObjectViewer.Tests;

/// <summary>
/// Runs the proposal checks on every conflict of real merge projects (NAVOBJ_MERGE_PROJECTS, ';'-separated
/// .navmerge files; skipped when unset). Taking one side's version unchanged must never be rejected as
/// invented names or broken structure: those checks only exist to catch what an AI made up.
/// </summary>
public class ProposalCheckCorpusTests(ITestOutputHelper output)
{
    [Fact]
    public void Taking_either_side_of_a_real_conflict_never_trips_the_invention_checks()
    {
        string? projects = Environment.GetEnvironmentVariable("NAVOBJ_MERGE_PROJECTS");
        if (string.IsNullOrWhiteSpace(projects))
            return;

        var failures = new List<string>();
        var stats = new Dictionary<string, (int Ok, int Rejected)>();
        foreach (string file in projects.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var ws = new Workspace();
            ws.OpenProject(file);
            MergeRun run = ProjectMerger.Run(ws);
            foreach (ObjectMerge om in run.Objects.Where(o => o.Conflicts.Count > 0))
                foreach (MergeConflict c in om.Conflicts)
                {
                    var candidates = new List<(string Name, ConflictResolution R)>
                    {
                        ("TakeTarget", new(Resolution.TakeTarget)),
                        ("TakeOther", new(Resolution.TakeOther)),
                    };
                    if (c.TargetText is not null) candidates.Add(("Manual=target", new(Resolution.Manual, c.TargetText)));
                    if (c.OtherText is not null) candidates.Add(("Manual=other", new(Resolution.Manual, c.OtherText)));
                    if (c.TargetThenOtherText is not null) candidates.Add(("TargetThenOther", new(Resolution.TargetThenOther)));

                    foreach ((string name, ConflictResolution r) in candidates)
                    {
                        ProposalCheckResult check = ProposalCheck.Run(run, om, c, r);
                        var s = stats.GetValueOrDefault(name);
                        stats[name] = check.IsValid ? (s.Ok + 1, s.Rejected) : (s.Ok, s.Rejected + 1);
                        if (!check.IsValid)
                            output.WriteLine($"{Path.GetFileName(file)} {om.Key} {c.Path} {name}: {string.Join(" | ", check.Errors.Select(e => e.Message))}");
                        if (name != "TargetThenOther" && check.Errors.Any(e => e.Message.Contains("appear in no version") || e.Message.Contains("exist in no version") || e.Message.Contains("in no export")))
                            failures.Add($"{om.Key} {c.Path} {name}: {check.Format()}");
                    }
                }
        }
        foreach (var (name, (ok, rejected)) in stats)
            output.WriteLine($"{name}: {ok} passed, {rejected} rejected");
        Assert.Empty(failures);
    }
}
