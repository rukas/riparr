using Riparr.Core.Status;

namespace Riparr.Infrastructure.Status;

/// <summary>
/// Background work Riparr runs on a release after a rip (AI suggestions, contact sheets, episode splitting,
/// promoting to the library), as the status API reports it: what's running now, by release, with its
/// progress text. Each service already tracks this for its own UI; this is the common view of it.
/// </summary>
public interface IReleaseTaskSource
{
    /// <summary>The task kind in the API: <c>ai_identify</c>, <c>contact_sheets</c>, <c>episode_split</c>, <c>promote</c>.</summary>
    string TaskKind { get; }

    /// <summary>Releases with this work running now, and what it's doing ("Making contact sheets (3 of 30)").</summary>
    IReadOnlyDictionary<Guid, string> RunningTasks { get; }

    /// <summary>Bytes done for a running task that measures itself that way (a promote's copy); null otherwise.</summary>
    StatusTaskBytes? BytesFor(Guid releaseId) => null;

    /// <summary>Raised with the release id when its work starts, progresses or ends.</summary>
    event Action<Guid>? Changed;
}
