namespace Riparr.Core.Abstractions;

/// <summary>Transcribes a short window of a ripped title's speech — dialogue evidence for titles with no
/// subtitles (telling TV episodes apart). Runs locally; nothing is uploaded.</summary>
public interface ISpeechTranscriber
{
    /// <summary>Whether a speech model is configured.</summary>
    bool Enabled { get; }

    /// <summary>Text of a few minutes of speech from the middle of the title, or null when it can't be read.</summary>
    Task<string?> TranscribeAsync(string videoPath, double durationSeconds, CancellationToken ct = default);
}
