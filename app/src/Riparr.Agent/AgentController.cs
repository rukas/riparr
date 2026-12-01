using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Agent.Core;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Infrastructure.Drives;
using Riparr.Infrastructure.MakeMkv;
using Riparr.Infrastructure.Mock;

namespace Riparr.Agent;

/// <summary>
/// Owns the running <see cref="AgentRuntime"/> and this PC's drive and MakeMKV services (the same ones Riparr
/// uses for a server's own drives), and starts a fresh runtime when the settings change. <c>--mock</c> swaps in
/// Riparr's fixture-driven mock drives and MakeMKV, for trying the agent with no disc.
/// </summary>
public sealed class AgentController(bool mock, ILogger logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AgentRuntime? Runtime { get; private set; }

    public bool Mock => mock;

    public AgentSettings Settings { get; private set; } = new();

    public static string Version =>
        typeof(AgentController).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+')[0] ?? "0.0.0";

    /// <summary>Raised when the runtime's status changes or a new runtime starts (from any thread).</summary>
    public event Action? Changed;

    /// <summary>Stop the current runtime (if any) and start one with these settings.</summary>
    public async Task StartAsync(AgentSettings settings)
    {
        await _gate.WaitAsync();
        try
        {
            if (Runtime is { } old)
            {
                old.Changed -= OnChanged;
                await old.DisposeAsync();
            }

            Settings = settings.Clone();
            var (drives, makeMkv, install) = Services(settings);
            var runtime = new AgentRuntime(settings, drives, makeMkv, install, logger, Version);
            runtime.Changed += OnChanged;
            runtime.SweepStaging();
            Runtime = runtime;
            await runtime.StartAsync();
            logger.LogInformation("Agent {Version} started for {Server}{Mock}", Version, settings.ServerUrl, mock ? " (mock drives)" : "");
        }
        finally
        {
            _gate.Release();
        }
        OnChanged();
    }

    private void OnChanged() => Changed?.Invoke();

    private (IDriveService, IMakeMkvClient, Func<MakeMkvInstall>) Services(AgentSettings settings)
    {
        var options = new RiparrOptions
        {
            DataPath = AgentSettings.DataDirectory,
            MakeMkv = { ExecutablePath = WindowsMakeMkv.Resolve(settings.MakeMkvPath) },
            Mock = { Enabled = mock, RipSeconds = 10, AgentDrives = true },
        };
        var monitor = new FixedOptionsMonitor<RiparrOptions>(options);

        if (mock)
        {
            var fixtures = new MockFixtureProvider(monitor, NullLogger<MockFixtureProvider>.Instance);
            return (new MockDriveService(fixtures), new MockMakeMkvClient(fixtures, monitor),
                () => new MakeMkvInstall(true, "mock", true));
        }

        // A rip hard-killed mid-launch can leave its track-selection rule in MakeMKV's settings; put the user's
        // own rule back before anything rips (what the server does for its own drives at startup).
        var backup = MakeMkvSelectionSettings.BackupPath(options.DataPath);
        try
        {
            if (File.Exists(backup)) MakeMkvSelectionSettings.RestoreAndClearBackup(backup);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Restoring a stranded MakeMKV selection rule failed");
        }

        return (new WindowsDriveService(), new MakeMkvCliClient(monitor), () => WindowsMakeMkv.Install(settings.MakeMkvPath));
    }

    public async ValueTask DisposeAsync()
    {
        if (Runtime is { } runtime)
        {
            runtime.Changed -= OnChanged;
            await runtime.DisposeAsync();
        }
    }
}
