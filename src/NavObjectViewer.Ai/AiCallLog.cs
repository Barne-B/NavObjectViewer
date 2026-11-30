using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace NavObjectViewer.Ai;

/// <summary>One logged AI call. Prompts and code are not logged, only what was asked for and what it cost.</summary>
public sealed record AiCallEntry(
    DateTime At,
    string Provider,
    string Model,
    string Purpose,
    string? Project,
    long? InputTokens,
    long? OutputTokens,
    long? CachedInputTokens,
    double Seconds,
    string? Error);

/// <summary>Logs every request to %LOCALAPPDATA%\NavObjectViewer\ai-log\yyyy-MM-dd.jsonl.</summary>
public sealed class AiCallLog(IChatClient inner, string provider, string model, string? directory = null) : DelegatingChatClient(inner)
{
    private static readonly object Gate = new();

    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NavObjectViewer", "ai-log");

    private readonly string _directory = directory ?? DefaultDirectory;

    /// <summary>Key in <see cref="ChatOptions.AdditionalProperties"/> naming why a call was made ("chat", "proposal").</summary>
    public const string PurposeKey = "nov.purpose";

    /// <summary>Key in <see cref="ChatOptions.AdditionalProperties"/> naming the merge project.</summary>
    public const string ProjectKey = "nov.project";

    public event Action<AiCallEntry>? Logged;

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            ChatResponse response = await base.GetResponseAsync(messages, Strip(options), cancellationToken);
            Write(options, response.Usage, sw.Elapsed.TotalSeconds, null);
            return response;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Write(options, null, sw.Elapsed.TotalSeconds, ex.Message);
            throw;
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        UsageDetails? usage = null;
        string? error = null;
        IAsyncEnumerator<ChatResponseUpdate> e = base.GetStreamingResponseAsync(messages, Strip(options), cancellationToken).GetAsyncEnumerator(cancellationToken);
        try
        {
            while (true)
            {
                ChatResponseUpdate update;
                try
                {
                    if (!await e.MoveNextAsync())
                        break;
                    update = e.Current;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    error = ex.Message;
                    throw;
                }
                foreach (UsageContent u in update.Contents.OfType<UsageContent>())
                {
                    usage ??= new UsageDetails();
                    usage.Add(u.Details);
                }
                yield return update;
            }
        }
        finally
        {
            await e.DisposeAsync();
            Write(options, usage, sw.Elapsed.TotalSeconds, error);
        }
    }

    /// <summary>The bookkeeping keys are ours; providers must not receive them.</summary>
    private static ChatOptions? Strip(ChatOptions? options)
    {
        if (options?.AdditionalProperties is not { } props || !(props.ContainsKey(PurposeKey) || props.ContainsKey(ProjectKey)))
            return options;
        ChatOptions copy = options.Clone();
        copy.AdditionalProperties = new AdditionalPropertiesDictionary(props.Where(p => p.Key is not PurposeKey and not ProjectKey));
        return copy;
    }

    private void Write(ChatOptions? options, UsageDetails? usage, double seconds, string? error)
    {
        var entry = new AiCallEntry(
            DateTime.Now, provider, options?.ModelId ?? model,
            options?.AdditionalProperties?.TryGetValue(PurposeKey, out object? p) == true ? p?.ToString() ?? "" : "chat",
            options?.AdditionalProperties?.TryGetValue(ProjectKey, out object? pr) == true ? pr?.ToString() : null,
            usage?.InputTokenCount, usage?.OutputTokenCount, usage?.CachedInputTokenCount,
            Math.Round(seconds, 2), error);
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(_directory);
                File.AppendAllText(Path.Combine(_directory, $"{DateTime.Now:yyyy-MM-dd}.jsonl"), JsonSerializer.Serialize(entry) + Environment.NewLine);
            }
        }
        catch (IOException)
        {
            // Logging must never break a call.
        }
        Logged?.Invoke(entry);
    }
}
