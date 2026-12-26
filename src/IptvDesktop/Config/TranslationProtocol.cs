using IptvDesktop.Services;

namespace IptvDesktop.Config;

internal static class TranslationProtocol
{
    public const string Ollama = "ollama";
    public const string DefaultOllamaModel = "hy-mt3:latest";
    public const string Chat = "openai-chat";
    public const string Responses = "openai-responses";
    public const string Claude = "anthropic-messages";
    public const string Gemini = "gemini";

    public static string Resolve(SubtitleOptions.TranslationOptions options) =>
        options.Protocol?.Trim().ToLowerInvariant() switch
        {
            Ollama => Ollama,
            Responses => Responses,
            Claude or "claude" or "anthropic" => Claude,
            Gemini => Gemini,
            null or "" when Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var url)
                && url.IsLoopback && url.Port == 11434 => Ollama,
            _ => Chat
        };

    public static bool IsLocalOllama(SubtitleOptions.TranslationOptions options) =>
        Resolve(options) == Ollama && OllamaLauncher.IsLocalOllamaEndpoint(options.Endpoint);

    public static string DefaultEndpoint(string protocol) => protocol switch
    {
        Ollama => "http://127.0.0.1:11434",
        Claude => "https://api.anthropic.com/v1",
        Gemini => "https://generativelanguage.googleapis.com/v1beta",
        _ => "https://api.openai.com/v1"
    };
}
