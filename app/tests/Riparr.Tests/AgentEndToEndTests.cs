using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Riparr.Agent.Core;
using Riparr.Core.Abstractions;
using Riparr.Core.Agents;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Infrastructure.Agents;
using Riparr.Infrastructure.Drives;
using Riparr.Infrastructure.Mock;
using Riparr.Web.Agents;

namespace Riparr.Tests;

// A real server (Kestrel, the agent hub, the upload endpoint, the router) and a real agent runtime with mock
// drives and MakeMKV, talking over SignalR and HTTP on localhost.
public sealed class AgentEndToEndTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Riparr-agent-tests", Guid.NewGuid().ToString("N"));
    private WebApplication _app = null!;
    private string _url = null!;
    private RiparrOptions _serverOptions = null!;
    private readonly List<AgentRuntime> _agents = [];

    private string ServerData => Path.Combine(_root, "server");
    private string Output => Path.Combine(_root, "output");

    private DriveRouter Router => _app.Services.GetRequiredService<DriveRouter>();
    private AgentRegistry Registry => _app.Services.GetRequiredService<AgentRegistry>();
    private SqliteAgentStore Store => _app.Services.GetRequiredService<SqliteAgentStore>();

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(ServerData);
        _serverOptions = new RiparrOptions { DataPath = ServerData };

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IOptionsMonitor<RiparrOptions>>(new FixedOptionsMonitor<RiparrOptions>(_serverOptions));
        builder.Services.AddSingleton<IDriveRegistryStore, Riparr.Infrastructure.Configuration.SqliteDriveRegistryStore>();
        builder.Services.AddSingleton<DriveRegistry>();
        builder.Services.AddSingleton(new DriveSourceCatalog(local: null));
        builder.Services.AddSingleton<DriveRouter>();
        builder.Services.AddSingleton<SqliteAgentStore>();
        builder.Services.AddSingleton<AgentRegistry>();
        builder.Services.AddRiparrAgentHub();

        _app = builder.Build();
        _app.MapAgentEndpoints();
        await _app.StartAsync();
        _url = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public async Task DisposeAsync()
    {
        foreach (var agent in _agents) await agent.DisposeAsync();
        await _app.StopAsync();
        await _app.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private AgentRuntime StartAgent(string token, string name = "Laptop", double minFreeGb = 0, int ripSeconds = 1, bool overlap = true,
        string version = "test", Func<IDriveService, IDriveService>? wrapDrives = null)
    {
        var (provider, options) = MockTestHelpers.ProviderFor(MockTestHelpers.SampleFixture(matchEnabled: true), ripSeconds);
        var monitor = new FixedOptionsMonitor<RiparrOptions>(options);
        var settings = new AgentSettings
        {
            ServerUrl = _url,
            Token = token,
            Name = name,
            StagingPath = Path.Combine(_root, "agent-staging-" + name),
            MinFreeSpaceGb = minFreeGb,
            OverlapUploads = overlap,
        };
        var runtime = new AgentRuntime(settings, wrapDrives?.Invoke(new MockDriveService(provider)) ?? new MockDriveService(provider), new MockMakeMkvClient(provider, monitor),
            () => new MakeMkvInstall(true, "1.18.1", true), NullLogger.Instance, version)
        {
            PollInterval = TimeSpan.FromMilliseconds(100),
            // The mock disc's titles claim tens of GB; a CI runner has less than that free.
            FreeBytes = _ => 2L << 40,
        };
        _agents.Add(runtime);
        runtime.StartAsync();
        return runtime;
    }

    private string Pair(string name = "Laptop") => Store.Create(name).Token;

    private static async Task WaitForAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Never happened: {what}");
            await Task.Delay(50);
        }
    }

    private async Task<IReadOnlyList<OpticalDrive>> AgentDrivesAsync()
    {
        IReadOnlyList<OpticalDrive> drives = [];
        await WaitForAsync(() =>
        {
            drives = Router.ListDrivesAsync().GetAwaiter().GetResult();
            return drives.Count > 0 && drives.All(d => !d.Offline);
        }, "the agent's drives on the server");
        return drives;
    }

    [Fact]
    public async Task A_paired_agent_connects_and_its_drives_appear_under_its_name()
    {
        var agent = StartAgent(Pair());

        var drives = await AgentDrivesAsync();

        Assert.All(drives, d => Assert.Equal("Laptop", d.SourceName));
        Assert.All(drives, d => Assert.False(d.IsLocal));
        Assert.Equal(AgentConnectionState.Connected, agent.Status.State);
        Assert.True(await Router.IsAvailableAsync());
        var source = Assert.Single(Registry.Agents);
        Assert.Equal("1.18.1", source.Hello?.MakeMkvVersion);
        Assert.True(source.Hello?.MakeMkvKeySet);
    }

    [Fact]
    public async Task An_agent_older_than_the_server_is_offered_the_servers_version()
    {
        var agent = StartAgent(Pair(), version: "0.0.1");
        await AgentDrivesAsync();

        Assert.Equal("0.0.1", agent.Status.AgentVersion);
        Assert.Equal(Riparr.Web.AppVersion.Current, agent.Status.UpdateVersion);
    }

    [Fact]
    public async Task An_agent_that_isnt_a_release_build_is_offered_nothing()
    {
        var agent = StartAgent(Pair());
        await AgentDrivesAsync();

        Assert.Null(agent.Status.UpdateVersion);
    }

    [Fact]
    public async Task An_unknown_token_is_refused()
    {
        var agent = StartAgent("rpa_not-a-real-token");

        await WaitForAsync(() => agent.Status.State == AgentConnectionState.Refused, "refused");

        Assert.Contains("token", agent.Status.Error);
        Assert.Empty(await Router.ListDrivesAsync());
    }

    [Fact]
    public async Task Scans_parse_on_the_server_and_match_a_local_scan_of_the_same_disc()
    {
        StartAgent(Pair());
        var drive = (await AgentDrivesAsync())[0];

        var remote = await Router.ScanDiscAsync(drive.Index, 0);

        // The same fixture scanned in-process, as a local drive would be.
        var (provider, options) = MockTestHelpers.ProviderFor(MockTestHelpers.SampleFixture(matchEnabled: true));
        var local = await new MockMakeMkvClient(provider, new FixedOptionsMonitor<RiparrOptions>(options)).ScanDiscAsync(0, 0);

        remote.DiscInfo.ScanSeconds = local.DiscInfo.ScanSeconds = null;
        Assert.NotEmpty(remote.DiscInfo.Titles);
        Assert.Equal(JsonSerializer.Serialize(local.DiscInfo), JsonSerializer.Serialize(remote.DiscInfo));
        Assert.Equal(local.RawOutput, remote.RawOutput);
    }

    [Fact]
    public async Task Structure_reads_come_from_the_agent()
    {
        StartAgent(Pair());
        var drive = (await AgentDrivesAsync())[0];

        var structure = await Router.ReadDiscStructureAsync(drive.Index);

        Assert.NotNull(structure);
        Assert.NotEmpty(structure.Files);
    }

    [Fact]
    public async Task A_title_rip_hands_back_at_once_and_its_file_lands_in_the_server_staging_folder()
    {
        // Overlapping (the default): the rip ends when MakeMKV does; the file is collected as the worker does.
        var agent = StartAgent(Pair());
        var drive = (await AgentDrivesAsync())[0];
        var scan = await Router.ScanDiscAsync(drive.Index, 0);
        var title = scan.DiscInfo.Titles[0].Index;
        var outDir = Path.Combine(Output, "job1");

        Assert.True(Router.DefersOutput(drive.Index));
        var progress = new List<RipProgress>();
        await foreach (var p in Router.RipTitleAsync(drive.Index, title, outDir, 0)) progress.Add(p);
        var arriving = Router.WaitForOutputAsync(drive.Index, title, outDir, null);
        var path = arriving is null ? Directory.GetFiles(outDir).Single() : await arriving;

        var file = Assert.Single(Directory.GetFiles(outDir));
        Assert.Equal(path, file);
        Assert.Equal($"mock_t{title:00}.mkv", Path.GetFileName(file));
        Assert.Equal(64 * 1024, new FileInfo(file).Length);
        Assert.Contains(progress, p => p.OverallPercent == 100);
        // The agent cleans up after itself.
        await WaitForAsync(() => agent.Status.Ops.Count == 0, "the agent's op to finish");
        Assert.Empty(Directory.GetDirectories(agent.Settings.StagingPath));
    }

    [Fact]
    public async Task Without_overlap_a_title_rip_ends_once_its_file_is_here()
    {
        StartAgent(Pair(), overlap: false);
        var drive = (await AgentDrivesAsync())[0];
        var scan = await Router.ScanDiscAsync(drive.Index, 0);
        var title = scan.DiscInfo.Titles[0].Index;
        var outDir = Path.Combine(Output, "job-no-overlap");

        Assert.False(Router.DefersOutput(drive.Index));
        await foreach (var _ in Router.RipTitleAsync(drive.Index, title, outDir, 0)) { }

        Assert.Null(Router.WaitForOutputAsync(drive.Index, title, outDir, null));
        Assert.Equal($"mock_t{title:00}.mkv", Path.GetFileName(Assert.Single(Directory.GetFiles(outDir))));
    }

    [Fact]
    public async Task Overlapping_title_rips_all_arrive()
    {
        StartAgent(Pair());
        var drive = (await AgentDrivesAsync())[0];
        var scan = await Router.ScanDiscAsync(drive.Index, 0);
        var outDir = Path.Combine(Output, "job-overlap");

        // As the worker does: rip each title, collect its file in the background, go straight on to the next.
        var arriving = new List<Task<string>>();
        foreach (var t in scan.DiscInfo.Titles)
        {
            await foreach (var _ in Router.RipTitleAsync(drive.Index, t.Index, outDir, 0)) { }
            if (Router.WaitForOutputAsync(drive.Index, t.Index, outDir, null) is { } upload) arriving.Add(upload);
        }
        await Task.WhenAll(arriving);

        var expected = scan.DiscInfo.Titles.Select(t => $"mock_t{t.Index:00}.mkv").Order().ToList();
        Assert.Equal(expected, Directory.GetFiles(outDir).Select(f => Path.GetFileName(f)).Order().ToList());
    }

    [Fact]
    public async Task A_one_pass_rip_uploads_every_title()
    {
        StartAgent(Pair());
        var drive = (await AgentDrivesAsync())[0];
        var scan = await Router.ScanDiscAsync(drive.Index, 0);
        var outDir = Path.Combine(Output, "job2");

        Assert.True(Router.SupportsRipAllFor(drive.Index));
        await foreach (var _ in Router.RipAllAsync(drive.Index, outDir, 0)) { }

        var expected = scan.DiscInfo.Titles.Select(t => $"mock_t{t.Index:00}.mkv").Order().ToList();
        Assert.Equal(expected, Directory.GetFiles(outDir).Select(f => Path.GetFileName(f)).Order().ToList());
    }

    [Fact]
    public async Task Canceling_on_the_server_stops_the_agent_and_clears_its_staging()
    {
        var agent = StartAgent(Pair(), ripSeconds: 20);
        var drive = (await AgentDrivesAsync())[0];
        var scan = await Router.ScanDiscAsync(drive.Index, 0);
        using var cts = new CancellationTokenSource();

        var rip = Task.Run(async () =>
        {
            await foreach (var _ in Router.RipTitleAsync(drive.Index, scan.DiscInfo.Titles[0].Index, Path.Combine(Output, "job3"), 0, ct: cts.Token)) { }
        });
        await WaitForAsync(() => agent.Status.Ops.Count == 1, "the rip to start on the agent");
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rip);
        await WaitForAsync(() => agent.Status.Ops.Count == 0, "the agent to stop the rip");
        Assert.Empty(Directory.GetDirectories(agent.Settings.StagingPath));
    }

    [Fact]
    public async Task The_agent_refuses_a_rip_that_would_break_its_free_space_floor()
    {
        // A floor no disk has.
        StartAgent(Pair(), minFreeGb: 1_000_000);
        var drive = (await AgentDrivesAsync())[0];
        var scan = await Router.ScanDiscAsync(drive.Index, 0);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in Router.RipTitleAsync(drive.Index, scan.DiscInfo.Titles[0].Index, Path.Combine(Output, "job4"), 0)) { }
        });

        Assert.Contains("Not enough free space on Laptop", ex.Message);
        Assert.Contains("minimum free space", ex.Message);
    }

    [Fact]
    public async Task When_the_agent_goes_away_its_drives_stay_listed_as_offline_under_the_same_numbers()
    {
        var agent = StartAgent(Pair());
        var before = await AgentDrivesAsync();

        await agent.DisposeAsync();
        _agents.Remove(agent);
        await WaitForAsync(() => !Registry.Agents.Single().Connected, "the server to see the agent go");

        var after = await Router.ListDrivesAsync();
        Assert.Equal(before.Select(d => d.Index), after.Select(d => d.Index));
        Assert.All(after, d => Assert.True(d.Offline));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Router.ScanDiscAsync(before[0].Index, 0));
        Assert.False(await Router.IsAvailableAsync());
    }

    // The mock drives behind a switch: off, the PC no longer has them.
    private sealed class UnpluggableDrives(IDriveService inner) : IDriveService
    {
        public volatile bool Unplugged;

        public async Task<IReadOnlyList<OpticalDrive>> ListDrivesAsync(CancellationToken ct = default) =>
            Unplugged ? [] : await inner.ListDrivesAsync(ct);
        public Task<DiscStructure?> ReadDiscStructureAsync(int driveIndex, CancellationToken ct = default) =>
            inner.ReadDiscStructureAsync(driveIndex, ct);
        public Task EjectAsync(int driveIndex, CancellationToken ct = default) => inner.EjectAsync(driveIndex, ct);
    }

    [Fact]
    public async Task Drives_unplugged_from_the_agents_pc_stay_listed_as_disconnected_on_both_sides()
    {
        UnpluggableDrives drives = null!;
        var agent = StartAgent(Pair(), wrapDrives: d => drives = new UnpluggableDrives(d));
        var before = await AgentDrivesAsync();

        drives.Unplugged = true;
        await WaitForAsync(() => agent.Status.Drives.All(d => d.Disconnected), "the agent to miss its drives");
        await WaitForAsync(() => Router.ListDrivesAsync().GetAwaiter().GetResult().All(d => d.Disconnected), "the server to hear of it");
        Assert.Equal(before.Select(d => d.Name), agent.Status.Drives.Select(d => d.Name));
        Assert.Equal(before.Select(d => d.Index), (await Router.ListDrivesAsync()).Select(d => d.Index));

        drives.Unplugged = false;
        await WaitForAsync(() => agent.Status.Drives.All(d => !d.Disconnected), "the agent to see its drives again");
        await WaitForAsync(() => Router.ListDrivesAsync().GetAwaiter().GetResult().All(d => !d.Disconnected), "the server to hear of it");
        Assert.Equal(before.Select(d => d.Index), (await Router.ListDrivesAsync()).Select(d => d.Index));

        // Unplugged with the agent gone too: the server can't tell any more, so they read as offline.
        drives.Unplugged = true;
        await WaitForAsync(() => Router.ListDrivesAsync().GetAwaiter().GetResult().All(d => d.Disconnected), "the server to hear of it");
        await agent.DisposeAsync();
        _agents.Remove(agent);
        await WaitForAsync(() => !Registry.Agents.Single().Connected, "the server to see the agent go");
        Assert.All(await Router.ListDrivesAsync(), d => Assert.True(d is { Offline: true, Disconnected: false }));
    }

    [Fact]
    public async Task Requests_without_a_valid_token_are_rejected()
    {
        using var http = new HttpClient { BaseAddress = new Uri(_url) };

        var upload = await http.PutAsync($"{AgentProtocol.UploadPath}/{Guid.NewGuid()}/x.mkv", new ByteArrayContent([1]));
        var hub = await http.PostAsync($"{AgentProtocol.HubPath}/negotiate?negotiateVersion=1", null);

        Assert.Equal(HttpStatusCode.Unauthorized, upload.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, hub.StatusCode);
    }

    [Theory]
    [InlineData("bytes 0-9/10", true, 0, 10)]
    [InlineData("bytes 5-9/10", true, 5, 10)]
    [InlineData("bytes */0", true, 0, 0)]
    [InlineData("bytes */10", false, 0, 10)]
    [InlineData("bytes 9-5/10", false, 9, 10)]
    [InlineData("items 0-9/10", false, 0, 0)]
    public void Content_range_parsing(string header, bool ok, long start, long total)
    {
        Assert.Equal(ok, AgentEndpoints.TryParseRange(header, out var s, out var t));
        if (ok) Assert.Equal((start, total), (s, t));
    }
}
