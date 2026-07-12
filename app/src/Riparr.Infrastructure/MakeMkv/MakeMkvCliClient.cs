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

    public Task<bool> IsAvailableAsync(CancellationToken ct = default) =>
        Task.FromResult(ExecutableExists(ResolveExecutable()));

    public async Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct = default)
    {
        var exe = ResolveExecutable();
        if (!ExecutableExists(exe))
            throw new InvalidOperationException($"MakeMKV not found at: {exe}");

        var (exitCode, stdout) = await RunAsync(
            exe, [$"--minlength={minLengthSec}", "--robot", "info", $"disc:{driveIndex}"], ct);

        if (exitCode != 0)
            throw new InvalidOperationException($"MakeMKV failed to read disc. Exit code: {exitCode}");

        var discInfo = MakeMkvRobotParser.Parse(stdout);
        return new MakeMkvScanResult(discInfo, stdout);
    }

    public async IAsyncEnumerable<RipProgress> RipTitleAsync(
        int driveIndex, int titleIndex, string outDir, int minLengthSec,
        string? selectionRule = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var exe = ResolveExecutable();
        if (!ExecutableExists(exe))
            throw new InvalidOperationException($"MakeMKV not found at: {exe}");

        Directory.CreateDirectory(outDir);

        // Track selection: makemkvcon reads app_DefaultSelectionString at process start (there's no
        // per-track CLI flag and --profile is deprecated), so set the exact per-title rule now and
        // restore the previous value in the finally below — a MakeMKV GUI on the same box keeps its
        // configured rule. A sidecar backup file is written alongside so that if the process is hard-killed
        // mid-rip (the finally never runs), startup reconciliation restores the previous value instead of
        // leaving our rule stranded in the user's MakeMKV config. Best-effort: if settings can't be
        // written, the rip proceeds with MakeMKV's defaults rather than failing.
        var ruleApplied = false;
        var backupPath = MakeMkvSelectionSettings.BackupPath(_options.CurrentValue.DataPath);
        if (!string.IsNullOrEmpty(selectionRule))
        {
            try
            {
                MakeMkvSelectionSettings.BackupAndWrite(selectionRule, backupPath);
                ruleApplied = true;
            }
            catch { /* best effort */ }
        }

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
                     $"disc:{driveIndex}", titleIndex.ToString(), outDir,
                 })
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        var parser = new MakeMkvProgressParser();

        try
        {
            string? line;
            while ((line = await proc.StandardOutput.ReadLineAsync(ct)) is not null)
            {
                var progress = parser.ProcessLine(line);
                if (progress is not null) yield return progress;
            }
            await proc.WaitForExitAsync(ct);
            await stderrTask;
        }
        finally
        {
            if (ruleApplied)
            {
                // Restores the snapshotted value and removes the sidecar — a clean finish leaves no crash marker.
                try { MakeMkvSelectionSettings.RestoreAndClearBackup(backupPath); } catch { /* best effort */ }
            }
            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* best effort */ }
            }
        }

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"MakeMKV ripping failed for title {titleIndex}. Exit code: {proc.ExitCode}");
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

    private static async Task<(int ExitCode, string StdOut)> RunAsync(string exe, string[] args, CancellationToken ct)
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
        await stderrTask; // drain so the process can exit cleanly
        return (proc.ExitCode, stdout);
    }
}
