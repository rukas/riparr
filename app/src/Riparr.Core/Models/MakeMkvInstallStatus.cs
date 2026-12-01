using System.Text.Json.Serialization;

namespace Riparr.Core.Models;

/// <summary>
/// What the Docker entrypoint last did about MakeMKV, read from <c>{DataPath}/makemkv-install.json</c>. The
/// entrypoint installs <c>MAKEMKV_VERSION</c> (or the image's pinned version) when it isn't the one built yet, and
/// rewrites the file whenever that changes something; an unchanged start leaves it alone. Only the Docker image
/// writes it: on Windows or Linux without Docker the user installs MakeMKV and there's no file.
/// </summary>
/// <param name="Result"><see cref="ResultInstalled"/> (first install), <see cref="ResultUpdated"/>,
/// <see cref="ResultUnchanged"/> or <see cref="ResultFailed"/>.</param>
/// <param name="Requested">The version asked for: <c>MAKEMKV_VERSION</c>, or <see cref="Pinned"/> when that's blank.</param>
/// <param name="Installed">The version running now, which after a failure is the earlier build. Null when none is.</param>
/// <param name="Previous">The version before this change, if there was one.</param>
/// <param name="Pinned">The version this image installs when <c>MAKEMKV_VERSION</c> is blank.</param>
/// <param name="Verified">How the new build's downloads were checked: <see cref="VerifiedPinned"/> (checksums in the
/// image), <see cref="VerifiedPublished"/> (makemkv.com's published checksums) or <see cref="VerifiedNone"/> (no
/// checksum anywhere). Null when nothing was downloaded.</param>
/// <param name="Message">The entrypoint's one-line summary, e.g. "MakeMKV updated 1.18.1 → 2.0.0 on restart."</param>
/// <param name="At">When the entrypoint wrote it.</param>
/// <param name="Seen">The user dismissed the notice about it.</param>
public sealed record MakeMkvInstallStatus(
    string Result,
    string? Requested,
    string? Installed,
    string? Previous,
    string? Pinned,
    string? Verified,
    string? Message,
    DateTimeOffset? At,
    bool Seen = false)
{
    public const string ResultInstalled = "installed";
    public const string ResultUpdated = "updated";
    public const string ResultUnchanged = "unchanged";
    public const string ResultFailed = "failed";

    public const string VerifiedPinned = "pinned";
    public const string VerifiedPublished = "published";
    public const string VerifiedNone = "none";

    /// <summary>The requested version couldn't be installed (see <see cref="Message"/>).</summary>
    [JsonIgnore]
    public bool Failed => Result == ResultFailed;

    /// <summary>This start installed a new MakeMKV build.</summary>
    [JsonIgnore]
    public bool Changed => Result is ResultInstalled or ResultUpdated;

    /// <summary>The running build was installed from downloads nothing could check.</summary>
    [JsonIgnore]
    public bool Unverified => Changed && Verified == VerifiedNone;

    /// <summary>The user picked a version other than the image's pin.</summary>
    [JsonIgnore]
    public bool Overridden => Requested is not null && Pinned is not null && Requested != Pinned;

    /// <summary>Worth a one-time notice: something changed or failed, and it hasn't been dismissed.</summary>
    [JsonIgnore]
    public bool NeedsNotice => !Seen && (Changed || Failed);
}
