using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Parsing;

namespace Riparr.Infrastructure.MakeMkv;

/// <summary>
/// Real MakeMKV client: shells out to <c>makemkvcon</c> and feeds robot output to
/// <see cref="MakeMkvRobotParser"/>. The
/// executable is resolved from options, falling back to the platform default
/// (<c>makemkvcon64.exe</c> on Windows, <c>makemkvcon</c> on PATH on Linux).
/// </summary>
public sealed class MakeMkvCliClient(IOptionsMonitor<RiparrOptions> options) : IMakeMkvClient
{
    private readonly IOptionsMonitor<RiparrOptions> _options = options;

    // Serializes the launch window of rips that need a track-selection rule: the rule lives in the
    // GLOBAL MakeMKV settings.conf (read once at makemkvcon startup), so two parallel rips writing
    // it unguarded would silently keep the wrong tracks. Held from rule-write through process start
    // until the first stdout line (proof makemkvcon initialized and read its settings - a heuristic,
    // but the exposure window is tiny); the multi-hour progress stream runs ungated.
    private static readonly SemaphoreSlim _settingsGate = new(1, 1);

    public Task<bool> IsAvailableAsync(CancellationToken ct = default) =>
        Task.FromResult(ExecutableExists(ResolveExecutable()));

    public async Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct = default)
    {
        var exe = ResolveExecutable();
        if (!ExecutableExists(exe))
            throw new InvalidOperationException($"MakeMKV not found at: {exe}");

        var timer = System.Diagnostics.Stopwatch.StartNew();
        var (exitCode, stdout, stderr) = await RunAsync(
            exe, [$"--minlength={minLengthSec}", "--robot", "info", $"disc:{driveIndex}"], ct);

        if (exitCode != 0)
            throw new InvalidOperationException(MakeMkvFailureDetail.From(stdout)
                .Append($"MakeMKV failed to read disc. Exit code: {exitCode}.", stderr));

        var discInfo = MakeMkvRobotParser.Parse(stdout);
        // Every rip run repeats this scan, so its length drives one-pass vs per-title ripping.
        discInfo.ScanSeconds = timer.Elapsed.TotalSeconds;
        return new MakeMkvScanResult(discInfo, stdout);
    }

    public IAsyncEnumerable<RipProgress> RipTitleAsync(
        int driveIndex, int titleIndex, string outDir, int minLengthSec,
        string? selectionRule = null, CancellationToken ct = default) =>
        RipAsync(driveIndex, titleIndex.ToString(System.Globalization.CultureInfo.InvariantCulture), outDir, minLengthSec, selectionRule, ct);

    public bool SupportsRipAll => true;

    public IAsyncEnumerable<RipProgress> RipAllAsync(
        int driveIndex, string outDir, int minLengthSec, string? selectionRule = null, CancellationToken ct = default) =>
        RipAsync(driveIndex, "all", outDir, minLengthSec, selectionRule, ct);

    // titleId is a title number or "all" (makemkvcon accepts nothing in between).
    private async IAsyncEnumerable<RipProgress> RipAsync(
        int driveIndex, string titleId, string outDir, int minLengthSec,
        string? selectionRule, [EnumeratorCancellation] CancellationToken ct)
    {
        var exe = ResolveExecutable();
        if (!ExecutableExists(exe))
            throw new InvalidOperationException($"MakeMKV not found at: {exe}");

        Directory.CreateDirectory(outDir);

        // Track selection: makemkvcon reads app_DefaultSelectionString at process start (there's no
        // per-track CLI flag and --profile is deprecated), so set the exact per-title rule under the
        // settings gate and restore the previous value once the process has started (first stdout
        // line) - a MakeMKV GUI on the same box keeps its configured rule, and a parallel rip on
        // another drive can't pick up this title's rule. A sidecar backup file is written alongside
        // so that if the process is hard-killed mid-launch (the finally never runs), startup
        // reconciliation restores the previous value instead of leaving our rule stranded in the
        // user's MakeMKV config. The gate keeps the single sidecar exclusive too. Best-effort: if
        // settings can't be written, the rip proceeds with MakeMKV's defaults rather than failing.
        var ruleApplied = false;
        var gateHeld = false;
        var backupPath = MakeMkvSelectionSettings.BackupPath(_options.CurrentValue.DataPath);

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // --robot makes makemkvcon emit machine-readable progress (PRGC/PRGV/PRGT) to stdout, which
        // MakeMkvProgressParser reads. Without it the progress is human-readable text and won't parse,
        // leaving the current-title bar stuck at "Starting…".
        foreach (var a in new[]
                 {
                     "--robot", $"--minlength={minLengthSec}", "--progress=-same", "mkv",
                     $"disc:{driveIndex}", titleId, outDir,
                 })
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = new Process { StartInfo = psi };
        Task<string>? stderrTask = null;
        var parser = new MakeMkvProgressParser();
        var said = new MakeMkvFailureDetail();
        var stderr = "";

        // Restore the snapshotted selection rule (clearing the crash sidecar) + release the launch
        // gate; idempotent so it can run both after the first output line (the normal path) and
        // from the finally (early failure).
        void RestoreRuleAndReleaseGate()
        {
            if (ruleApplied)
            {
                ruleApplied = false;
                try { MakeMkvSelectionSettings.RestoreAndClearBackup(backupPath); } catch { /* best effort */ }
            }
            if (gateHeld)
            {
                gateHeld = false;
                _settingsGate.Release();
            }
        }

        if (!string.IsNullOrEmpty(selectionRule))
        {
            await _settingsGate.WaitAsync(ct);
            gateHeld = true;
            try
            {
                MakeMkvSelectionSettings.BackupAndWrite(selectionRule, backupPath);
                ruleApplied = true;
            }
            catch { /* best effort */ }
        }

        try
        {
            proc.Start();
            stderrTask = proc.StandardError.ReadToEndAsync(ct);

            string? line;
            var awaitingStartup = true;
            while ((line = await proc.StandardOutput.ReadLineAsync(ct)) is not null)
            {
                if (awaitingStartup)
                {
                    // First output: makemkvcon is up and has read its settings - safe to restore.
                    awaitingStartup = false;
                    RestoreRuleAndReleaseGate();
                }
                said.Observe(line);
                var progress = parser.ProcessLine(line);
                if (progress is not null) yield return progress;
            }
            await proc.WaitForExitAsync(ct);
            stderr = await stderrTask;
        }
        finally
        {
            RestoreRuleAndReleaseGate();
            // HasExited itself throws if Start() never succeeded - keep it inside the guard.
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* best effort */ }
        }

        if (proc.ExitCode != 0)
            throw new InvalidOperationException(
                said.Append($"MakeMKV ripping failed for title {titleId}. Exit code: {proc.ExitCode}.", stderr));
    }

    private string ResolveExecutable()
    {
        var configured = _options.CurrentValue.MakeMkv.ExecutablePath;
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        return OperatingSystem.IsWindows()
            ? @"C:\Program Files (x86)\MakeMKV\makemkvcon64.exe"
            : "makemkvcon";
    }

    private static bool ExecutableExists(string exe)
    {
        if (Path.IsPathRooted(exe)) return File.Exists(exe);

        // Bare command name (e.g. Linux): look it up on PATH.
        var paths = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator) ?? [];
        return paths.Any(dir =>
        {
            try { return File.Exists(Path.Combine(dir, exe)); }
            catch { return false; }
        });
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(string exe, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        proc.Start();

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        try
        {
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* best effort */ }
            throw;
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask; // drained so the process can exit cleanly; shown when it failed
        return (proc.ExitCode, stdout, stderr);
    }
}
