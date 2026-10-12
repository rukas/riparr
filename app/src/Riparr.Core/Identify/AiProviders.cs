using Riparr.Core.Configuration;

namespace Riparr.Core.Identify;

/// <summary>A provider preset: the defaults a blank <see cref="AiOptions"/> field falls back to.</summary>
public sealed record AiProvider(string Name, string BaseUrl, string? DefaultModel, string? KeyEnvVar, int DefaultRequestsPerMinute);

/// <summary>Provider presets and the effective settings resolved from <see cref="AiOptions"/>.</summary>
public static class AiProviders
{
    // Model choice from the phase-0 spike: 3.8 Flash at low reasoning matched Pro's labels at ~2s a title.
    // 10 RPM keeps a free-tier key (5-15 RPM per model) mostly clear of 429s; 429s are retried anyway.
    public static readonly AiProvider Gemini = new(
        "Gemini", "https://generativelanguage.googleapis.com/v1beta/openai/", "gemini-3.8-flash", "GEMINI_API_KEY", 10);

    public static readonly AiProvider OpenAI = new("OpenAI", "https://api.openai.com/v1/", null, "OPENAI_API_KEY", 30);

    public static readonly AiProvider Custom = new("Custom", "", null, null, 10);

    public static IReadOnlyList<AiProvider> All { get; } = [Gemini, OpenAI, Custom];

    public static AiProvider For(string? name) =>
        All.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? Gemini;

    // Windows: a user-level variable set after Riparr started isn't in its process environment; read it too.
    private static string? ReadEnvironment(string name) =>
        Environment.GetEnvironmentVariable(name)
        ?? (OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User) : null);

    /// <summary>The settings actually used for a request, with provider defaults and env-var key fallback applied.</summary>
    public static ResolvedAiSettings Resolve(AiOptions options, Func<string, string?>? env = null)
    {
        env ??= ReadEnvironment;
        var provider = For(options.Provider);
        var key = !string.IsNullOrWhiteSpace(options.ApiKey)
            ? options.ApiKey.Trim()
            : provider.KeyEnvVar is { } v ? env(v)?.Trim() : null;
        return new ResolvedAiSettings(
            provider,
            BaseUrl: string.IsNullOrWhiteSpace(options.BaseUrl) ? provider.BaseUrl : options.BaseUrl.Trim(),
            ApiKey: string.IsNullOrEmpty(key) ? null : key,
            Model: string.IsNullOrWhiteSpace(options.Model) ? provider.DefaultModel : options.Model.Trim(),
            ReasoningEffort: string.IsNullOrWhiteSpace(options.ReasoningEffort) ? null : options.ReasoningEffort.Trim().ToLowerInvariant(),
            RequestsPerMinute: options.RequestsPerMinute > 0 ? options.RequestsPerMinute : provider.DefaultRequestsPerMinute);
    }
}

/// <summary>Effective AI settings. <see cref="Problem"/> says why a request can't be made, or null.</summary>
public sealed record ResolvedAiSettings(
    AiProvider Provider, string BaseUrl, string? ApiKey, string? Model, string? ReasoningEffort, int RequestsPerMinute)
{
    public string? Problem =>
        string.IsNullOrWhiteSpace(BaseUrl) ? "No base URL set for the AI provider."
        : !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _) ? "The AI base URL isn't a valid URL."
        : string.IsNullOrWhiteSpace(Model) ? "No AI model set."
        : ApiKey is null && Provider.KeyEnvVar is not null ? $"No API key: set one in Settings → AI or the {Provider.KeyEnvVar} environment variable."
        : null;
}
