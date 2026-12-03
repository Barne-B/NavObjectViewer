using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using NavObjectViewer.Core.Customize;
using NavObjectViewer.Core.Model;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Services;

namespace NavObjectViewer.Core.Projects;

/// <summary>An indexed export file or folder registered under an alias.</summary>
public sealed class ExportSource
{
    private readonly Dictionary<(NavObjectType, int), NavObject> _byKey = [];

    private ExportSource(string alias, string path, bool isFolder, List<NavObject> objects, IReadOnlyList<string>? paths = null)
    {
        Alias = alias;
        Path = path;
        IsFolder = isFolder;
        Objects = objects;
        Paths = paths ?? [path];
        foreach (NavObject o in objects)
            _byKey.TryAdd((o.Type, o.Id), o);
    }

    /// <summary>All files this source was built from (main export first).</summary>
    public IReadOnlyList<string> Paths { get; }

    /// <summary>True when the export contains the whole database (a missing object was deleted).</summary>
    public bool Complete { get; init; }

    public string Alias { get; }
    public string Path { get; }
    public bool IsFolder { get; }
    public IReadOnlyList<NavObject> Objects { get; }

    public NavObject? Find(NavObjectType type, int id) => _byKey.GetValueOrDefault((type, id));

    public CalObject Parse(NavObject obj) => CalParser.Parse(ObjectReader.ReadExportBytes(obj));

    /// <summary>Index a file (using the index cache) or a folder of *.txt exports.</summary>
    public static ExportSource Load(string alias, string path, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        string full = System.IO.Path.GetFullPath(path);
        var indexer = new ObjectIndexer();

        if (Directory.Exists(full))
            return new ExportSource(alias, full, true, indexer.IndexDirectory(full, recursive: true, progress, ct));

        if (!File.Exists(full))
            throw new FileNotFoundException($"Export '{full}' does not exist.", full);

        List<NavObject>? objects = IndexCache.TryLoad(full);
        if (objects is null)
        {
            objects = indexer.IndexFile(full, progress, ct);
            IndexCache.Save(full, objects);
        }
        return new ExportSource(alias, full, false, objects);
    }

    /// <summary>
    /// Combine several exports into one source; an object in a later file replaces the same
    /// object from earlier files (supplementary exports are newer).
    /// </summary>
    public static ExportSource LoadMany(string alias, IReadOnlyList<string> paths, bool complete,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (paths.Count == 0)
            throw new ArgumentException("A source needs at least one export.", nameof(paths));

        var merged = new Dictionary<(NavObjectType, int), NavObject>();
        foreach (string p in paths)
            foreach (NavObject o in Load(alias, p, progress, ct).Objects)
                merged[(o.Type, o.Id)] = o;

        var objects = merged.Values.OrderBy(o => o.Type).ThenBy(o => o.Id).ToList();
        string main = System.IO.Path.GetFullPath(paths[0]);
        return new ExportSource(alias, main, Directory.Exists(main), objects, paths.Select(System.IO.Path.GetFullPath).ToList())
        {
            Complete = complete,
        };
    }

    public override string ToString() => $"{Alias}: {Path} ({Objects.Count} objects)";
}

/// <summary>
/// The open sources and merge project of one session. Shared by the UI, the in-app AI
/// and the MCP server so they all see the same state.
/// </summary>
public sealed class Workspace
{
    private readonly ConcurrentDictionary<string, ExportSource> _sources = new(StringComparer.OrdinalIgnoreCase);

    public Workspace() => Changes = new ChangeSession(this);

    public MergeProject? Project { get; private set; }

    /// <summary>The change set of an open customize project.</summary>
    public ChangeSession Changes { get; }

    /// <summary>
    /// True when a window of the app owns this workspace: MCP clients attached to the app may read
    /// and propose, but opening projects, merging and adding exports stay with the user.
    /// </summary>
    public bool OwnedByApp { get; set; }

    /// <summary>Runs state changes on the owner's thread (the UI dispatcher in the app); direct by default.</summary>
    public Action<Action> Dispatch { get; set; } = action => action();

    /// <summary>Run <paramref name="func"/> through <see cref="Dispatch"/> and return its result or rethrow its exception.</summary>
    public T Invoke<T>(Func<T> func)
    {
        T result = default!;
        ExceptionDispatchInfo? error = null;
        Dispatch(() =>
        {
            try
            {
                result = func();
            }
            catch (Exception ex)
            {
                error = ExceptionDispatchInfo.Capture(ex);
            }
        });
        error?.Throw();
        return result;
    }

    /// <summary>Raised when proposals were stored or dropped outside the UI (e.g. by an attached MCP client).</summary>
    public event Action? ProposalsChanged;

    public void NotifyProposalsChanged() => ProposalsChanged?.Invoke();

    /// <summary>The last merge run of the open project (set by the UI or the MCP merge tool).</summary>
    public Merge.MergeRun? LastMerge { get; set; }

    public IReadOnlyCollection<ExportSource> Sources => _sources.Values.OrderBy(s => s.Alias).ToList();

    public event Action? Changed;

    public ExportSource Open(string path, string? alias = null, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        alias = string.IsNullOrWhiteSpace(alias) ? DefaultAlias(path) : alias.Trim();
        ExportSource source = ExportSource.Load(alias, path, progress, ct);
        _sources[alias] = source;
        Changed?.Invoke();
        return source;
    }

    /// <summary>Open a merge project and register its sources as "base", "a" and "b".</summary>
    public MergeProject OpenProject(string path, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        MergeProject project = MergeProject.Load(path);
        if (project.Kind == ProjectKind.Customize && project.Source(SourceRole.B) is null)
            throw new InvalidDataException($"'{path}' is a customize project without a database export.");
        foreach (string alias in _sources.Keys.Where(a => a is "base" or "a" or "b").ToList())
            _sources.TryRemove(alias, out _);
        foreach (ProjectSource s in project.Sources)
        {
            ct.ThrowIfCancellationRequested();
            LoadRole(project, s, progress, ct);
        }
        Project = project;
        LastMerge = null;
        Changes.RecheckAll();
        Changed?.Invoke();
        return project;
    }

    /// <summary>
    /// Add a supplementary export to a role of the open project (e.g. objects the merge asked
    /// for), save the project and reload that role.
    /// </summary>
    public ExportSource AddExport(SourceRole role, string path, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        MergeProject project = Project ?? throw new InvalidOperationException("Open a merge project first.");
        string full = System.IO.Path.GetFullPath(path);
        if (!File.Exists(full) && !Directory.Exists(full))
            throw new FileNotFoundException($"Export '{full}' does not exist.", full);

        ProjectSource? source = project.Source(role);
        if (source is null)
        {
            source = new ProjectSource { Role = role, Label = System.IO.Path.GetFileNameWithoutExtension(full), Path = full };
            project.Sources.Add(source);
        }
        else if (!project.ResolvePaths(source).Contains(full, StringComparer.OrdinalIgnoreCase))
            source.AdditionalPaths.Add(full);

        ExportSource loaded = LoadRole(project, source, progress, ct);
        if (project.FilePath is not null)
            project.Save(project.FilePath);
        LastMerge = null;
        Changes.RecheckAll();
        Changed?.Invoke();
        return loaded;
    }

    private ExportSource LoadRole(MergeProject project, ProjectSource s, IProgress<double>? progress, CancellationToken ct)
    {
        ExportSource loaded = ExportSource.LoadMany(AliasOf(s.Role), project.ResolvePaths(s).ToList(), s.Complete, progress, ct);
        _sources[AliasOf(s.Role)] = loaded;
        return loaded;
    }

    public static string AliasOf(SourceRole role) => role.ToString().ToLowerInvariant();

    public ExportSource Get(string alias)
        => _sources.TryGetValue(alias, out ExportSource? s)
            ? s
            : throw new KeyNotFoundException(
                $"No source '{alias}'. Open sources: {(_sources.IsEmpty ? "none" : string.Join(", ", _sources.Keys))}.");

    public bool TryGet(string alias, out ExportSource? source) => _sources.TryGetValue(alias, out source);

    private string DefaultAlias(string path)
    {
        string stem = System.IO.Path.GetFileNameWithoutExtension(path.TrimEnd('\\', '/'));
        string alias = stem;
        for (int n = 2; _sources.ContainsKey(alias) && !string.Equals(_sources[alias].Path, System.IO.Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase); n++)
            alias = $"{stem}-{n}";
        return alias;
    }
}
