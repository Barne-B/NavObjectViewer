using System.Text.Json;
using System.Text.Json.Serialization;

namespace NavObjectViewer.Ai;

public enum AiProvider
{
    Claude,
    Grok,
}

/// <summary>Which AI to use (per user, not per project). The API key lives in the Windows Credential Manager.</summary>
public sealed class AiSettings
{
    public const string DefaultClaudeModel = "claude-opus-5-5";
    public const string DefaultGrokModel = "grok-4";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public AiProvider Provider { get; set; } = AiProvider.Claude;
    public string ClaudeModel { get; set; } = DefaultClaudeModel;
    public string GrokModel { get; set; } = DefaultGrokModel;

    /// <summary>low, medium, high, xhigh or max (Claude). Conflict proposals need careful reading: high.</summary>
    public string Effort { get; set; } = "high";

    [JsonIgnore]
    public string Model => Provider == AiProvider.Claude ? ClaudeModel : GrokModel;

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NavObjectViewer", "ai.json");

    public static AiSettings Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<AiSettings>(File.ReadAllText(path), Json) ?? new AiSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // A broken settings file falls back to the defaults.
        }
        return new AiSettings();
    }

    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }
}
