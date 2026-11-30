using System.ClientModel;
using Anthropic.Exceptions;

namespace NavObjectViewer.Ai;

/// <summary>Turns provider exceptions into one sentence a developer can act on.</summary>
public static class AiErrors
{
    public static string Friendly(Exception ex, AiProvider provider)
    {
        Exception e = ex is AggregateException { InnerException: { } inner } ? inner : ex;
        return e switch
        {
            AnthropicUnauthorizedException => $"The {provider} API key was rejected. Check it in the AI settings.",
            AnthropicForbiddenException => $"The {provider} API key may not use this model. Check the model in the AI settings.",
            AnthropicNotFoundException => "The model was not found. Check the model name in the AI settings.",
            AnthropicRateLimitException => "Rate limit reached. Wait a moment and try again.",
            Anthropic5xxException => $"{provider} is overloaded or unavailable right now. Try again in a minute.",
            AnthropicBadRequestException bad => $"The request was refused: {FirstLine(bad.Message)}",
            ClientResultException { Status: 401 } => $"The {provider} API key was rejected. Check it in the AI settings.",
            ClientResultException { Status: 404 } => "The model was not found. Check the model name in the AI settings.",
            ClientResultException { Status: 429 } => "Rate limit reached. Wait a moment and try again.",
            ClientResultException { Status: >= 500 } => $"{provider} is overloaded or unavailable right now. Try again in a minute.",
            HttpRequestException => $"No connection to {provider}: {FirstLine(e.Message)}",
            _ => FirstLine(e.Message),
        };
    }

    private static string FirstLine(string message)
    {
        string line = message.Split('\n', 2)[0].Trim();
        return line.Length > 300 ? line[..300] + "…" : line;
    }
}
