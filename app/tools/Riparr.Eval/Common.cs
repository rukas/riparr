using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Riparr.Core.Configuration;

namespace Riparr.Eval;

/// <summary>A fixed <see cref="IOptionsMonitor{T}"/> for the app services the tool reuses.</summary>
public sealed class StaticOptions(RiparrOptions value) : IOptionsMonitor<RiparrOptions>
{
    public RiparrOptions CurrentValue => value;
    public RiparrOptions Get(string? name) => value;
    public IDisposable? OnChange(Action<RiparrOptions, string?> listener) => null;
}

public static class Common
{
    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Environment variable, falling back to the Windows user scope (keys set there don't reach
    /// shells started before they were set).</summary>
    public static string? Env(string name)
    {
        var v = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(v) && OperatingSystem.IsWindows())
            v = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);
        return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    }

    /// <summary>Riparr options from Riparr__* environment variables (like the app) plus tool overrides.</summary>
    public static RiparrOptions Options(Args args, string dataPath)
    {
        var o = new RiparrOptions { DataPath = dataPath };
        o.MakeMkv.ExecutablePath = args.Get("makemkv") ?? Env("Riparr__MakeMkv__ExecutablePath");
        o.Tools.FfmpegPath = args.Get("ffmpeg") ?? Env("Riparr__Tools__FfmpegPath");
        o.Tmdb.ApiReadAccessToken = Env("Riparr__Tmdb__ApiReadAccessToken") ?? "";
        o.Ai.Enabled = true;
        o.Ai.Provider = args.Get("provider") ?? Env("Riparr__Ai__Provider") ?? "Gemini";
        o.Ai.BaseUrl = args.Get("base-url") ?? Env("Riparr__Ai__BaseUrl");
        o.Ai.ApiKey = Env("Riparr__Ai__ApiKey");
        o.Ai.Model = args.Get("model") ?? Env("Riparr__Ai__Model");
        o.Ai.ReasoningEffort = args.Get("effort") ?? Env("Riparr__Ai__ReasoningEffort") ?? "low";
        o.Ai.RequestsPerMinute = args.Int("rpm") ?? 0;
        o.Ai.SpeechModel = args.Get("speech-model") ?? Env("Riparr__Ai__SpeechModel");

        // The provider presets read their key env var from the process; mirror a user-scope one into it.
        if (o.Ai.ApiKey is null)
        {
            foreach (var name in new[] { "GEMINI_API_KEY", "OPENAI_API_KEY" })
                if (Environment.GetEnvironmentVariable(name) is null && Env(name) is { } key)
                    Environment.SetEnvironmentVariable(name, key);
        }
        return o;
    }
}
