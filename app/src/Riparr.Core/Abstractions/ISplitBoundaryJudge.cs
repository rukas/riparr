namespace Riparr.Core.Abstractions;

/// <summary>Asks a vision model whether a chapter mark is where one episode ends and the next begins.</summary>
public interface ISplitBoundaryJudge
{
    /// <summary>AI is switched on and configured.</summary>
    bool Enabled { get; }

    /// <summary>Look at the 3×2 picture of a mark (three frames before it on top, three after it below).
    /// Null when the model couldn't be asked or gave no usable answer.</summary>
    Task<BoundaryAnswer?> JudgeAsync(byte[] sheet, BoundaryQuestion question, CancellationToken ct = default);
}

/// <summary>Context for one mark: the show, and where the mark sits in the title.</summary>
public sealed record BoundaryQuestion(string Show, int TitleIndex, int Chapter, double At, double TitleSeconds);

/// <param name="Ending">0–1: an episode ends just before the mark (end credits, closing logo, "to be continued").</param>
/// <param name="Beginning">0–1: an episode begins at the mark (recap, cold open, title sequence, episode title card).</param>
public sealed record BoundaryAnswer(double Ending, double Beginning, string Reason);
