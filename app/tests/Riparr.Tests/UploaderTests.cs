using System.Net;
using Riparr.Agent.Core;
using Riparr.Core.Agents;
using Riparr.Core.Models;
using Riparr.Infrastructure.Agents;

namespace Riparr.Tests;

/// <summary>
/// The agent's uploader sends one file at a time with no overall timeout, so a connection that dies silently
/// mustn't hold that one slot forever: a request with nothing moving is dropped and resumed.
/// </summary>
public sealed class UploaderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("riparr-upload-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string File64K()
    {
        var path = Path.Combine(_dir, "title_t00.mkv");
        File.WriteAllBytes(path, new byte[64 * 1024]);
        return path;
    }

    // Answers HEAD with how much the "server" holds; the first request of the given kind hangs until canceled.
    private sealed class StallingServer(HttpMethod stallOn) : HttpMessageHandler
    {
        private bool _stalled;
        public long Held { get; set; }
        public int Heads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Head) Heads++;
            if (request.Method == stallOn && !_stalled)
            {
                _stalled = true;
                if (request.Content is not null)
                {
                    // Take a little of the body, then go silent like a dropped Wi-Fi link.
                    var body = await request.Content.ReadAsStreamAsync(ct);
                    await body.ReadExactlyAsync(new byte[1024], ct);
                }
                await Task.Delay(Timeout.Infinite, ct);
            }
            if (request.Method == HttpMethod.Put && request.Content is not null)
            {
                var bytes = await request.Content.ReadAsByteArrayAsync(ct);
                Held += bytes.Length;
            }
            var response = new HttpResponseMessage(request.Method == HttpMethod.Put ? HttpStatusCode.NoContent : HttpStatusCode.OK);
            response.Headers.Add(AgentProtocol.UploadOffsetHeader, Held.ToString());
            return response;
        }
    }

    private static Uploader NewUploader(HttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://server/"), Timeout = Timeout.InfiniteTimeSpan }, () => "token")
        {
            StallTimeout = TimeSpan.FromMilliseconds(300),
            RetryDelay = TimeSpan.FromMilliseconds(10),
        };

    [Fact]
    public async Task A_put_that_stops_moving_is_dropped_and_resumed()
    {
        var server = new StallingServer(HttpMethod.Put);
        var uploader = NewUploader(server);

        var wanted = await uploader.UploadAsync(Guid.NewGuid(), File64K(), null, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(wanted);
        Assert.Equal(64 * 1024, server.Held);
        Assert.Equal(2, server.Heads);
    }

    [Fact]
    public async Task A_head_that_never_answers_is_retried()
    {
        var server = new StallingServer(HttpMethod.Head);
        var uploader = NewUploader(server);

        var wanted = await uploader.UploadAsync(Guid.NewGuid(), File64K(), null, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(wanted);
        Assert.Equal(64 * 1024, server.Held);
    }

    [Fact]
    public async Task The_callers_cancel_is_not_mistaken_for_a_stall()
    {
        var server = new StallingServer(HttpMethod.Put);
        var uploader = NewUploader(server);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            uploader.UploadAsync(Guid.NewGuid(), File64K(), null, cts.Token));
    }

    // A one-pass agent rip (not overlapping) whose file waits behind another upload says so, instead of leaving
    // MakeMKV's last "100%" on show.
    [Fact]
    public async Task A_finished_rip_with_files_still_to_come_reports_waiting_to_upload()
    {
        var op = new AgentOp(Guid.NewGuid(), "agent", "Laptop", _dir);
        op.Report(new RipProgress(100, 99, "Saving to MKV file"));
        op.FileReady(new AgentFile("title_t00.mkv", 64 * 1024));
        op.Finished(true, null);

        var seen = new List<RipProgress>();
        while (op.Progress.TryRead(out var p)) seen.Add(p);

        Assert.Equal("Waiting for Laptop to upload", seen[^1].CurrentOp);
        Assert.Equal(99, seen[^1].OverallPercent);
        Assert.False(op.Done);

        op.FileUploaded("title_t00.mkv");
        Assert.Single(await op.Uploads);
    }
}
