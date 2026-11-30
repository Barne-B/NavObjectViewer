using System.ClientModel;
using Anthropic;
using Anthropic.Helpers;
using Microsoft.Extensions.AI;
using OpenAI;

namespace NavObjectViewer.Ai;

/// <summary>Creates the chat client for the configured provider, wrapped with the call log.</summary>
public static class AiClientFactory
{
    public static readonly Uri GrokEndpoint = new("https://api.x.ai/v1");

    public static AiCallLog Create(AiSettings settings, string apiKey, string? logDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException($"No API key for {settings.Provider}. Enter it in the AI settings.");

        IChatClient inner = settings.Provider switch
        {
            AiProvider.Claude => Claude(settings.ClaudeModel, apiKey),
            AiProvider.Grok => new OpenAIClient(new ApiKeyCredential(apiKey), new OpenAIClientOptions { Endpoint = GrokEndpoint })
                .GetChatClient(settings.GrokModel).AsIChatClient(),
            _ => throw new ArgumentOutOfRangeException(nameof(settings)),
        };
        return new AiCallLog(inner, settings.Provider.ToString(), settings.Model, logDirectory);
    }

    /// <summary>
    /// Claude through the beta messages surface, so a request a safety classifier declines
    /// (stop reason "refusal", e.g. a false positive on security-looking code) is retried on
    /// the fallback model instead of failing.
    /// </summary>
    private static IChatClient Claude(string model, string apiKey)
    {
        var client = new AnthropicClient { ApiKey = apiKey };
        if (model.StartsWith("claude-opus-5", StringComparison.Ordinal) || model.StartsWith("claude-fable", StringComparison.Ordinal))
            client = new AnthropicClient { ApiKey = apiKey, Handlers = [new BetaRefusalFallbackHandler { Fallbacks = [new(RefusalFallbackModel)] }] };
        return client.Beta.AsIChatClient(model, 32_000);
    }

    public const string RefusalFallbackModel = "claude-opus-4-8";

    /// <summary>Options shared by all calls: model, effort (Claude), and the log's bookkeeping.</summary>
    public static ChatOptions Options(AiSettings settings, string purpose, string? project)
    {
        var options = new ChatOptions
        {
            ModelId = settings.Model,
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [AiCallLog.PurposeKey] = purpose,
                [AiCallLog.ProjectKey] = project ?? string.Empty,
            },
        };
        if (settings.Provider == AiProvider.Claude)
            options.Reasoning = new ReasoningOptions { Effort = ParseEffort(settings.Effort) };
        return options;
    }

    private static ReasoningEffort ParseEffort(string effort) => effort.ToLowerInvariant() switch
    {
        "low" => ReasoningEffort.Low,
        "medium" => ReasoningEffort.Medium,
        "xhigh" or "max" => ReasoningEffort.ExtraHigh,
        _ => ReasoningEffort.High,
    };
}
