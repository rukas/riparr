using Microsoft.Extensions.Logging;
using Riparr.Agent.Core;

namespace Riparr.Agent;

/// <summary>
/// Riparr Agent for Windows.
/// <list type="bullet">
/// <item>No arguments: the tray icon, with the window open (always on Settings until it's paired).</item>
/// <item><c>--tray</c>: start in the tray only (what Start with Windows uses).</item>
/// <item><c>--mock</c>: Riparr's mock drives and MakeMKV instead of this PC's, to try the agent with no disc.</item>
/// <item><c>--headless</c>: no UI at all; runs until killed. <c>--server</c>, <c>--token</c>, <c>--name</c> and
/// <c>--staging</c> override the saved settings (for testing). Logs go to <c>agent.log</c> as always.</item>
/// </list>
/// One agent per Windows user (a second start just exits); <c>RIPARR_AGENT_DATA</c> gives a test agent its
/// own settings and staging.
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var mock = args.Contains("--mock");
        var headless = args.Contains("--headless");

        var instance = "Local\\RiparrAgent-" + Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(AgentSettings.DataDirectory)))[..16];
        using var mutex = new Mutex(true, instance, out var first);
        if (!first)
        {
            if (!headless)
                MessageBox.Show("Riparr Agent is already running. It's in the tray, by the clock.", "Riparr Agent",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 1;
        }

        var logger = new FileLogger(Path.Combine(AgentSettings.DataDirectory, "agent.log"));
        var settings = AgentConfigStore.Load();
        Override(args, "--server", v => settings.ServerUrl = v);
        Override(args, "--token", v => settings.Token = v);
        Override(args, "--name", v => settings.Name = v);
        Override(args, "--staging", v => settings.StagingPath = v);

        // A newer agent, downloaded and run from somewhere new, takes over Start with Windows from the old copy.
        if (!mock)
        {
            try
            {
                if (StartWithWindows.AdoptIfNewer() is { } replaced)
                    logger.LogInformation("Start with Windows now runs this agent instead of {Old}", replaced);
            }
            catch (Exception ex) { logger.LogWarning(ex, "Couldn't check Start with Windows"); }
        }

        var controller = new AgentController(mock, logger);
        controller.StartAsync(settings).GetAwaiter().GetResult();

        try
        {
            if (headless)
            {
                using var stop = new ManualResetEventSlim();
                AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Set();
                stop.Wait();
                return 0;
            }

            ApplicationConfiguration.Initialize();
            // Light or dark, as Windows is set.
            Application.SetColorMode(SystemColorMode.System);
            Application.Run(new TrayContext(controller, showWindow: !args.Contains("--tray") || !settings.IsPaired));
            return 0;
        }
        finally
        {
            controller.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void Override(string[] args, string name, Action<string> set)
    {
        var at = Array.IndexOf(args, name);
        if (at >= 0 && at + 1 < args.Length) set(args[at + 1]);
    }
}
