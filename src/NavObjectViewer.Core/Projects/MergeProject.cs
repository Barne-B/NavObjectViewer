using System.Text.Json;
using System.Text.Json.Serialization;
using NavObjectViewer.Core.Customize;

namespace NavObjectViewer.Core.Projects;

/// <summary>What a project is for.</summary>
public enum ProjectKind
{
    /// <summary>Three-way merge of sides A and B over a common base.</summary>
    Merge,

    /// <summary>Changes to one database (source B) collected as a reviewed change set.</summary>
    Customize,
}

/// <summary>Role of a source in a merge: the common base and the two modified versions.</summary>
public enum SourceRole
{
    /// <summary>Common ancestor, e.g. standard NAV W1/DE at the CU both sides started from.</summary>
    Base,

    /// <summary>First modified version, e.g. the add-on (standard + add-on).</summary>
    A,

    /// <summary>Second modified version, e.g. the customer database.</summary>
    B,
}

/// <summary>Which side's changes are brought into which.</summary>
public enum MergeDirection
{
    /// <summary>Bring A's changes into B (e.g. add-on into the customer database).</summary>
    AIntoB,

    /// <summary>Bring B's changes into A (e.g. customer customizations into a new add-on version).</summary>
    BIntoA,
}

public sealed class ProjectSource
{
    public SourceRole Role { get; set; }

    /// <summary>Display name, e.g. "NAV 2018 CU12 W1", "Add-on CDO 7.02", "Customer DB".</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>Export file or folder; relative paths are resolved against the project file.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>
    /// Supplementary exports for this role (e.g. objects requested later). Objects in a later
    /// file replace the same object from earlier files.
    /// </summary>
    public List<string> AdditionalPaths { get; set; } = [];

    /// <summary>
    /// True when the export contains every object of that database, so a missing object means
    /// "deleted". False (default) for partial exports: a missing object means "not exported".
    /// </summary>
    public bool Complete { get; set; }
}

public sealed class ProjectRules
{
    /// <summary>ID ranges owned by side A, e.g. "6175270..6175399" (add-on range).</summary>
    public List<string> IdRangesA { get; set; } = [];

    /// <summary>ID ranges owned by side B, e.g. "50000..99999" (customer range).</summary>
    public List<string> IdRangesB { get; set; } = [];

    /// <summary>Comment marker added around merged code, e.g. "//CDO7.02".</summary>
    public string ModificationMarker { get; set; } = string.Empty;

    /// <summary>Tag appended to the Version List of merged objects, e.g. "CDO7.02".</summary>
    public string VersionTag { get; set; } = string.Empty;

    /// <summary>Objects that must never be changed, e.g. "Codeunit 80".</summary>
    public List<string> ProtectedObjects { get; set; } = [];

    public string Encoding { get; set; } = "cp850";
}

/// <summary>
/// A local development database to import and compile changes in (optional: customer systems
/// are usually reachable only by remote desktop).
/// </summary>
public sealed class FinSqlTarget
{
    /// <summary>Path to finsql.exe; empty means auto-detect.</summary>
    public string FinSqlPath { get; set; } = string.Empty;

    /// <summary>SQL Server instance, e.g. ".\NAVDEMO".</summary>
    public string Server { get; set; } = string.Empty;

    public string Database { get; set; } = string.Empty;
    public bool NtAuthentication { get; set; } = true;

    /// <summary>finsql SynchronizeSchemaChanges: No (default, works without a NAV server), Yes or Force.</summary>
    public string SynchronizeSchemaChanges { get; set; } = "No";

    /// <summary>NAV server for schema synchronization (only used when SynchronizeSchemaChanges is not No).</summary>
    public string NavServerName { get; set; } = string.Empty;

    public string NavServerInstance { get; set; } = string.Empty;
    public int? NavServerManagementPort { get; set; }

    [JsonIgnore]
    public bool IsConfigured => Server.Trim().Length > 0 && Database.Trim().Length > 0;
}

/// <summary>A resolved conflict, stored so a rerun (e.g. with the next add-on version) reapplies it.</summary>
public sealed class MergeDecision
{
    public string Object { get; set; } = string.Empty;
    public string NodePath { get; set; } = string.Empty;

    /// <summary>Hash of the conflicting texts the decision was made for.</summary>
    public string ConflictHash { get; set; } = string.Empty;

    public string Resolution { get; set; } = string.Empty;
    public string ResolvedText { get; set; } = string.Empty;
    public string By { get; set; } = string.Empty;
    public DateTime At { get; set; }
}

/// <summary>A suggested resolution (from an AI) waiting for a person to accept or reject it.</summary>
public sealed class ProposalRecord
{
    public string Object { get; set; } = string.Empty;
    public string NodePath { get; set; } = string.Empty;
    public string ConflictHash { get; set; } = string.Empty;
    public string Resolution { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string Explanation { get; set; } = string.Empty;
    public double Confidence { get; set; }
    public string By { get; set; } = string.Empty;
    public DateTime At { get; set; }
}

/// <summary>A merge project file (*.navmerge, JSON): sources with roles, goal, rules and decisions.</summary>
public sealed class MergeProject
{
    public const string Extension = ".navmerge";
    private const int CurrentFormat = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public int Format { get; set; } = CurrentFormat;
    public string Name { get; set; } = string.Empty;
    public ProjectKind Kind { get; set; } = ProjectKind.Merge;

    /// <summary>The merge goal in plain words; shown to the user and given to the AI.</summary>
    public string Goal { get; set; } = string.Empty;

    public MergeDirection Direction { get; set; } = MergeDirection.AIntoB;
    public List<ProjectSource> Sources { get; set; } = [];
    public ProjectRules Rules { get; set; } = new();
    public FinSqlTarget? FinSql { get; set; }
    public List<MergeDecision> Decisions { get; set; } = [];

    /// <summary>AI proposals not yet accepted or rejected (e.g. written by an MCP client).</summary>
    public List<ProposalRecord> Proposals { get; set; } = [];

    /// <summary>Cloud AI is used for this project only when this is switched on.</summary>
    public bool AiEnabled { get; set; }

    /// <summary>Customize projects: changed and new objects of the database, each reviewed before export or compile.</summary>
    public List<ObjectChange> Changes { get; set; } = [];

    /// <summary>The project file this project was loaded from or saved to.</summary>
    [JsonIgnore]
    public string? FilePath { get; private set; }

    public ProjectSource? Source(SourceRole role) => Sources.FirstOrDefault(s => s.Role == role);

    /// <summary>Absolute path of a source, resolving relative paths against the project file.</summary>
    public string ResolvePath(ProjectSource source) => Resolve(source.Path);

    /// <summary>All files of a source: the main export followed by its supplementary exports.</summary>
    public IEnumerable<string> ResolvePaths(ProjectSource source)
        => new[] { source.Path }.Concat(source.AdditionalPaths).Where(p => p.Length > 0).Select(Resolve);

    private string Resolve(string path)
    {
        if (System.IO.Path.IsPathRooted(path) || FilePath is null)
            return System.IO.Path.GetFullPath(path);
        return System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(FilePath)!, path));
    }

    public static MergeProject Load(string path)
    {
        using FileStream fs = File.OpenRead(path);
        MergeProject project = JsonSerializer.Deserialize<MergeProject>(fs, Json)
            ?? throw new InvalidDataException($"'{path}' is not a merge project.");
        if (project.Format > CurrentFormat)
            throw new InvalidDataException($"'{path}' was written by a newer version (format {project.Format}).");
        project.FilePath = System.IO.Path.GetFullPath(path);
        return project;
    }

    public void Save(string path)
    {
        string full = System.IO.Path.GetFullPath(path);
        string tmp = full + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, full, overwrite: true);
        FilePath = full;
    }
}
