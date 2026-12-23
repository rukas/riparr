using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Riparr.Core.Abstractions;
using Riparr.Core.Models;

namespace Riparr.Infrastructure.Drives;

/// <summary>
/// Windows optical-drive service: CIM enumeration of <c>Win32_CDROMDrive</c> sorted by drive letter
/// (so the index matches MakeMKV's <c>disc:N</c>), disc-structure reads of
/// <c>BDMV/STREAM/*.m2ts</c> or <c>VIDEO_TS/*.VOB</c> for hashing, and eject via
/// <c>IOCTL_STORAGE_EJECT_MEDIA</c>.
/// <para>
/// A drive stuck on a disc it can't read makes Windows wait on it: the CIM query (and anything that
/// touches that drive) can hang for minutes. Every call here therefore runs off the caller's thread with
/// a time limit, a hung query is never started twice, and when the query times out the last known
/// drives are returned with each one probed on its own, so only the stuck drive reads as not responding.
/// A drive that's unplugged loses its drive letter, which Windows answers without asking any drive: it drops
/// off the list even while a query is hung, and the hung query is given up for a new one.
/// </para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsDriveService : IDriveService
{
    /// <summary>How long the drive list may take before the drives are probed one by one.</summary>
    public static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How long a single drive may take to say whether it's ready.</summary>
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>How long reading a disc's file list for hashing may take.</summary>
    public static readonly TimeSpan StructureTimeout = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan EjectTimeout = TimeSpan.FromSeconds(30);

    // The Windows calls, replaceable so tests can hang, fail or unplug a drive.
    private readonly Func<IReadOnlyList<OpticalDrive>> _queryDrives;
    private readonly Func<IEnumerable<string>> _driveLetters;
    private readonly Func<string, bool> _isReady;

    public WindowsDriveService() : this(ListDrives, Environment.GetLogicalDrives, name => new DriveInfo(name).IsReady) { }

    internal WindowsDriveService(
        Func<IReadOnlyList<OpticalDrive>> queryDrives, Func<IEnumerable<string>> driveLetters, Func<string, bool> isReady)
    {
        _queryDrives = queryDrives;
        _driveLetters = driveLetters;
        _isReady = isReady;
    }

    /// <summary><see cref="QueryTimeout"/>, which tests shorten.</summary>
    internal TimeSpan QueryLimit { get; init; } = QueryTimeout;

    /// <summary><see cref="ProbeTimeout"/>, which tests shorten.</summary>
    internal TimeSpan ProbeLimit { get; init; } = ProbeTimeout;

    private readonly object _lock = new();
    private Task<IReadOnlyList<OpticalDrive>>? _query;
    private DateTime _queryStarted;
    // The machine's drive letters when _query started: once they change, its answer is out of date.
    private HashSet<string> _queryLetters = [];
    private IReadOnlyList<OpticalDrive> _last = [];
    // One probe per drive letter at a time: a probe of a stuck drive can hang, and polling must not pile
    // up a new hung thread every few seconds. A finished probe's verdict is reused for a while, so every
    // page doesn't wait on a fresh one.
    private readonly Dictionary<string, Probe> _probes = new(StringComparer.OrdinalIgnoreCase);

    // When each drive letter was last ejected here. A drive query started before that (or, when the query hangs,
    // the last known drives) would still say the disc is in: Windows' query stalls while another drive is busy
    // ripping, and the server would offer the ejected disc for review again.
    private readonly Dictionary<string, DateTime> _ejected = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long a finished probe's verdict stands before the drive is asked again.</summary>
    public static readonly TimeSpan ProbeFreshFor = TimeSpan.FromSeconds(15);

    private sealed class Probe
    {
        public Task<bool> Task = System.Threading.Tasks.Task.FromResult(false);
        public DateTime Started;
        public DateTime? Finished;

        // The verdict of the probe this one replaced: what callers get while this one is still within its
        // time limit, so re-checking a drive costs nobody a wait.
        public bool? Before;

        // Answered, and in time: a drive that takes longer than the limit is stuck even if it answers later.
        public bool RespondedWithin(TimeSpan limit) => Finished is { } f && f - Started <= limit && Task.IsCompletedSuccessfully;
    }

    // How long a call still waits on a query or probe that's been running since `started`: whatever is
    // left of its limit, so a query already known to be hung costs later callers (every page) nothing.
    private static TimeSpan Remaining(DateTime started, TimeSpan limit)
    {
        var left = limit - (DateTime.UtcNow - started);
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    public async Task<IReadOnlyList<OpticalDrive>> ListDrivesAsync(CancellationToken ct = default)
    {
        Task<IReadOnlyList<OpticalDrive>> query;
        TimeSpan wait;
        DateTime started;
        var letters = _driveLetters().Select(Letter).ToHashSet(StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            ForgetUnpluggedLocked(letters);
            // A query hung on a drive that has since been unplugged may never finish, and one started before a
            // drive was plugged in doesn't know it: ask again.
            if (_query is null || !letters.SetEquals(_queryLetters))
            {
                _query = OnOwnThread(_queryDrives);
                _queryStarted = DateTime.UtcNow;
                _queryLetters = letters;
            }
            query = _query;
            started = _queryStarted;
            wait = Remaining(_queryStarted, QueryLimit);
        }

        if (query.IsCompleted || await Task.WhenAny(query, Task.Delay(wait, ct)) == query)
        {
            // Done with it even when it failed, so the next call asks again instead of failing the same way forever.
            bool current;
            lock (_lock)
            {
                current = ReferenceEquals(_query, query);
                if (current) _query = null;
            }
            var drives = await query;
            lock (_lock)
            {
                drives = WithoutEjectedLocked(drives, started);
                // A query given up on (the drives changed under it) doesn't overwrite what's known since.
                if (current) _last = drives;
            }
            return drives;
        }
        ct.ThrowIfCancellationRequested();
        // Still running: Windows is waiting on a drive. The query is left to finish (it can't be cancelled)
        // and is reused by the next call instead of starting another.
        return await ProbeEachAsync(ct);
    }

    // A call that may hang gets its own thread: hung ones would use up the thread pool's, and a probe left waiting
    // for a pool thread would run out its time limit and call a working drive stuck.
    private static Task<T> OnOwnThread<T>(Func<T> call) =>
        Task.Factory.StartNew(call, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static string Letter(string name) => name.TrimEnd('\\');

    // An unplugged drive's letter is gone. Forget the drive, and its probe: one that hung may never finish, and
    // would call the drive stuck for good, even after it's plugged back in.
    private void ForgetUnpluggedLocked(HashSet<string> letters)
    {
        if (_last.Any(d => !letters.Contains(Letter(d.Name))))
            _last = [.. _last.Where(d => letters.Contains(Letter(d.Name))).Select((d, i) => d with { Index = i })];
        foreach (var name in _probes.Keys.Where(n => !letters.Contains(Letter(n))).ToList()) _probes.Remove(name);
    }

    // The last known drives (or, before any query finished, the drive letters Windows reports as CD/DVD,
    // which doesn't touch the media), each asked whether it's ready with a short time limit.
    private async Task<IReadOnlyList<OpticalDrive>> ProbeEachAsync(CancellationToken ct)
    {
        IReadOnlyList<OpticalDrive> known;
        lock (_lock) known = _last;
        if (known.Count == 0)
        {
            known = DriveInfo.GetDrives()
                .Where(d => d.DriveType == DriveType.CDRom)
                .Select(d => d.Name.TrimEnd('\\'))
                .Order(StringComparer.OrdinalIgnoreCase)
                .Select((letter, i) => new OpticalDrive(i, letter))
                .ToList();
        }

        return await Task.WhenAll(known.Select(async d =>
        {
            Probe probe;
            lock (_lock)
            {
                if (!_probes.TryGetValue(d.Name, out probe!)
                    || probe.Finished is { } finished && DateTime.UtcNow - finished > ProbeFreshFor)
                {
                    var started = new Probe { Started = DateTime.UtcNow, Before = probe?.RespondedWithin(ProbeLimit) };
                    started.Task = OnOwnThread(() =>
                    {
                        try { return _isReady(d.Name); }
                        finally { lock (_lock) started.Finished = DateTime.UtcNow; }
                    });
                    _probes[d.Name] = probe = started;
                }
            }
            var left = Remaining(probe.Started, ProbeLimit);
            if (!probe.Task.IsCompleted && left > TimeSpan.Zero && probe.Before is bool before)
                return d with { Responding = before };
            if (!probe.Task.IsCompleted)
                await Task.WhenAny(probe.Task, Task.Delay(left, ct));
            bool responding;
            lock (_lock) responding = probe.RespondedWithin(ProbeLimit);
            // A drive that answers keeps what was last known about its tray; one that doesn't is stuck.
            return d with { Responding = responding };
        }));
    }

    public async Task<DiscStructure?> ReadDiscStructureAsync(int driveIndex, CancellationToken ct = default)
    {
        var drives = await ListDrivesAsync(ct);
        if (driveIndex < 0 || driveIndex >= drives.Count || !drives[driveIndex].Responding) return null;

        // Drive letter comes back as "D:"; root it so Path.Combine doesn't treat it as drive-relative.
        var letter = drives[driveIndex].Name;
        var root = letter.EndsWith(':') ? letter + Path.DirectorySeparatorChar : letter;
        var read = Task.Run(() => DiscStructureReader.ReadFromRoot(root), CancellationToken.None);
        // A disc the drive struggles to read can stall the file listing; the MakeMKV scan still runs without it.
        return await Task.WhenAny(read, Task.Delay(StructureTimeout, ct)) == read ? await read : null;
    }

    public async Task EjectAsync(int driveIndex, CancellationToken ct = default)
    {
        var drives = await ListDrivesAsync(ct);
        if (driveIndex < 0 || driveIndex >= drives.Count) return;
        var name = drives[driveIndex].Name;
        var eject = Task.Run(() => Eject(name), CancellationToken.None);
        if (await Task.WhenAny(eject, Task.Delay(EjectTimeout, ct)) != eject || !eject.Result) return;
        lock (_lock)
        {
            _ejected[name] = DateTime.UtcNow;
            _last = [.. _last.Select(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ? d with { HasMedia = false } : d)];
        }
    }

    // A query that started before a drive's eject reports that drive empty; one started after it knows for itself
    // (the tray may have gone back in), and the eject is forgotten.
    private IReadOnlyList<OpticalDrive> WithoutEjectedLocked(IReadOnlyList<OpticalDrive> drives, DateTime queryStarted)
    {
        if (_ejected.Count == 0) return drives;
        foreach (var name in _ejected.Where(e => e.Value <= queryStarted).Select(e => e.Key).ToList()) _ejected.Remove(name);
        return [.. drives.Select(d => _ejected.ContainsKey(d.Name) ? d with { HasMedia = false } : d)];
    }

    private static IReadOnlyList<OpticalDrive> ListDrives()
    {
        var found = new List<(string Letter, string Caption, bool MediaLoaded, DriveHardwareId.Source Id, DriveHardwareInfo Hardware)>();
        using var searcher = new ManagementObjectSearcher(
            "SELECT Drive, Caption, MediaLoaded, SerialNumber, PNPDeviceID, MfrAssignedRevisionLevel FROM Win32_CDROMDrive");
        foreach (var o in searcher.Get())
        {
            using var mo = (ManagementObject)o;
            if (mo["Drive"] is not string letter || string.IsNullOrEmpty(letter)) continue;
            var caption = mo["Caption"] as string ?? "";
            var serial = (mo["SerialNumber"] as string)?.Trim();
            var pnp = (mo["PNPDeviceID"] as string)?.Trim();
            var id = new DriveHardwareId.Source(caption, serial, DriveHardwareId.PnpPath(pnp));
            // Win32_CDROMDrive.Manufacturer is the driver's "(Standard CD-ROM drives)"; the drive's own
            // inquiry data (vendor/product/revision) is in the PnP id.
            var (connection, vendor, product, revision) = DriveHardwareId.ParsePnpDeviceId(pnp);
            var firmware = (mo["MfrAssignedRevisionLevel"] as string)?.Trim() is { Length: > 0 } rev ? rev : revision;
            var hardware = new DriveHardwareInfo(vendor, product, firmware, string.IsNullOrEmpty(serial) ? null : serial,
                Connection: connection, DevicePath: pnp);
            found.Add((letter, caption, mo["MediaLoaded"] is true, id, hardware));
        }

        var sorted = found.OrderBy(d => d.Letter, StringComparer.OrdinalIgnoreCase).ToList();
        var sources = sorted.Select(d => d.Id).ToList();
        var ids = DriveHardwareId.Assign(sources);
        var shared = DriveHardwareId.SharedSerials(sources);
        return sorted
            .Select((d, i) => new OpticalDrive(i, d.Letter, d.Caption, d.MediaLoaded, HardwareId: ids[i],
                Hardware: d.Hardware with { SerialShared = shared[i] }))
            .ToList();
    }

    private static bool Eject(string driveLetter)
    {
        using var handle = CreateFile(
            $@"\\.\{driveLetter}", GenericRead, FileShareRead | FileShareWrite,
            IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) return false;
        return DeviceIoControl(handle, IoctlStorageEjectMedia, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint IoctlStorageEjectMedia = 0x2D4808;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode, IntPtr lpInBuffer, uint nInBufferSize,
        IntPtr lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);
}
