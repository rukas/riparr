using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Whisper.net;
using Whisper.net.Ggml;

namespace Riparr.Infrastructure.Identify;

/// <summary>
/// In-process speech-to-text with Whisper.net (whisper.cpp; CPU runtime ships in the app). ffmpeg pulls
/// a 16 kHz mono WAV of a window from the middle of the title; the ggml model named by
/// <c>Ai:SpeechModel</c> ("base.en", "small.en", "tiny.en", …) downloads once into
/// <c>{DataPath}/models</c> on first use. Off when <c>Ai:SpeechModel</c> is blank.
/// </summary>
public sealed class WhisperSpeechTranscriber(IOptionsMonitor<RiparrOptions> options, ILogger<WhisperSpeechTranscriber> logger)
    : ISpeechTranscriber, IDisposable
{
    private const int WindowSeconds = 150;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private WhisperFactory? _factory;
    private string? _factoryModel;

    public bool Enabled => ModelType(options.CurrentValue.Ai.SpeechModel) is not null;

    public async Task<string?> TranscribeAsync(string videoPath, double durationSeconds, CancellationToken ct = default)
    {
        var name = options.CurrentValue.Ai.SpeechModel?.Trim().ToLowerInvariant();
        if (ModelType(name) is not { } type) return null;

        await _gate.WaitAsync(ct);
        try
        {
            var factory = await GetFactoryAsync(name!, type, ct);
            if (factory is null) return null;

            var start = Math.Max(0, durationSeconds * 0.3);
            await using var wav = await ExtractAudioAsync(videoPath, start, ct);
            if (wav is null) return null;

            using var processor = factory.CreateBuilder()
                .WithLanguage(name!.EndsWith(".en", StringComparison.Ordinal) ? "en" : "auto")
                .Build();
            var text = new StringBuilder();
            await foreach (var segment in processor.ProcessAsync(wav, ct))
                text.AppendLine(segment.Text.Trim());
            var result = DialogueOnly(text.ToString());
            return result.Length == 0 ? null : result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Speech transcription failed for {File}", videoPath);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Whisper tags sound ("(upbeat music)", "[laughs]") and song lyrics ("♪ … ♪") on lines of their
    /// own; they don't tell episodes apart, so keep only spoken lines (minus a leading speaker dash).</summary>
    internal static string DialogueOnly(string transcript) => string.Join('\n', transcript
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(l => l.TrimStart('-', ' '))
        .Where(l => l.Length > 0
                    && !(l.StartsWith('(') && l.EndsWith(')'))
                    && !(l.StartsWith('[') && l.EndsWith(']'))
                    && !l.Contains('♪')));

    internal static GgmlType? ModelType(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "tiny" => GgmlType.Tiny,
        "tiny.en" => GgmlType.TinyEn,
        "base" => GgmlType.Base,
        "base.en" => GgmlType.BaseEn,
        "small" => GgmlType.Small,
        "small.en" => GgmlType.SmallEn,
        "medium" => GgmlType.Medium,
        "medium.en" => GgmlType.MediumEn,
        _ => null,
    };

    private async Task<WhisperFactory?> GetFactoryAsync(string name, GgmlType type, CancellationToken ct)
    {
        if (_factory is not null && _factoryModel == name) return _factory;

        var dir = Path.Combine(Path.GetFullPath(options.CurrentValue.DataPath), "models");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"ggml-{name}.bin");
        if (!File.Exists(path))
        {
            logger.LogInformation("Downloading Whisper model {Model} to {Path} (one-time)…", name, path);
            var temp = path + ".download";
            await using (var model = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(type, QuantizationType.NoQuantization, ct))
            await using (var file = File.Create(temp))
                await model.CopyToAsync(file, ct);
            File.Move(temp, path, overwrite: true);
        }

        _factory?.Dispose();
        _factory = WhisperFactory.FromPath(path);
        _factoryModel = name;
        return _factory;
    }

    private async Task<MemoryStream?> ExtractAudioAsync(string videoPath, double start, CancellationToken ct)
    {
        var ffmpeg = options.CurrentValue.Tools.FfmpegPath is { Length: > 0 } p ? p : "ffmpeg";
        var psi = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[]
                 {
                     "-hide_banner", "-loglevel", "error", "-ss", start.ToString("0.###", CultureInfo.InvariantCulture),
                     "-t", WindowSeconds.ToString(CultureInfo.InvariantCulture), "-i", videoPath,
                     "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", "-f", "wav", "pipe:1",
                 })
            psi.ArgumentList.Add(a);

        using var process = Process.Start(psi);
        if (process is null) return null;
        var audio = new MemoryStream();
        var copy = process.StandardOutput.BaseStream.CopyToAsync(audio, ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        await copy;
        if (process.ExitCode != 0 || audio.Length < 1024)
        {
            logger.LogDebug("ffmpeg couldn't extract audio from {File}: {Error}", videoPath, (await errors).Trim());
            return null;
        }
        audio.Position = 0;
        return audio;
    }

    public void Dispose()
    {
        _factory?.Dispose();
        _gate.Dispose();
    }
}
