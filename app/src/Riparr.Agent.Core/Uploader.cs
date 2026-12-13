using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Riparr.Core.Agents;

namespace Riparr.Agent.Core;

/// <summary>
/// Sends finished MKVs to the server, one at a time for the whole agent (a second upload over the same Wi-Fi
/// link wouldn't go any faster, and would slow the first). Resumable: it asks the server how much it holds
/// (<c>HEAD</c>) and sends the rest with a <c>Content-Range</c>, so a dropped connection costs only what was
/// in flight. A file the server no longer wants (its rip was canceled there) is given up on.
/// </summary>
public sealed class Uploader(HttpClient http, Func<string> token)
{
    private readonly SemaphoreSlim _one = new(1, 1);

    /// <summary>How many times a dropped upload is resumed before the file fails.</summary>
    public int MaxAttempts { get; init; } = 5;

    /// <summary>Waits between resumes, growing each time.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long a request may go without a byte moving before it's dropped and resumed. The client has no
    /// overall timeout (a title runs to tens of GB over Wi-Fi), and a connection that dies without a reset
    /// would otherwise hang forever, holding the one upload slot so every later file waits behind it.
    /// </summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Upload <paramref name="path"/> for rip <paramref name="opId"/>. <paramref name="progress"/> gets (bytes
    /// the server holds, total, bytes per second). Returns false when the server no longer wants the file.
    /// </summary>
    public async Task<bool> UploadAsync(
        Guid opId, string path, Action<long, long, double>? progress, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            var name = Path.GetFileName(path);
            var size = new FileInfo(path).Length;
            var url = $"{AgentProtocol.UploadPath}/{opId}/{Uri.EscapeDataString(name)}";

            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    var offset = await OffsetAsync(url, ct);
                    if (offset is null) return false;
                    if (offset.Value >= size)
                    {
                        progress?.Invoke(size, size, 0);
                        return true;
                    }
                    if (await PutAsync(url, path, offset.Value, size, progress, ct)) return true;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException
                    && !ct.IsCancellationRequested)
                {
                    // A stall shows up as a cancel that isn't the caller's: resume like any dropped connection.
                    if (attempt >= MaxAttempts)
                        throw ex is OperationCanceledException ? new IOException("The upload stalled.", ex) : ex;
                }
                await Task.Delay(RetryDelay * attempt, ct);
            }
        }
        finally
        {
            _one.Release();
        }
    }

    private HttpRequestMessage Request(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token());
        return request;
    }

    // How much of the file the server holds; null when it doesn't want it (unknown rip or file).
    private async Task<long?> OffsetAsync(string url, CancellationToken ct)
    {
        using var stall = new StallWatch(StallTimeout, ct);
        using var response = await http.SendAsync(Request(HttpMethod.Head, url), stall.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return response.Headers.TryGetValues(AgentProtocol.UploadOffsetHeader, out var values)
            && long.TryParse(values.FirstOrDefault(), out var offset) ? offset : 0;
    }

    // Send from offset to the end. True when the server has the whole file.
    private async Task<bool> PutAsync(
        string url, string path, long offset, long size, Action<long, long, double>? progress, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        file.Seek(offset, SeekOrigin.Begin);
        using var stall = new StallWatch(StallTimeout, ct);
        var counting = new ProgressStream(file, offset, size, progress, stall);

        using var request = Request(HttpMethod.Put, url);
        request.Content = new StreamContent(counting, 1 << 20);
        request.Content.Headers.ContentLength = size - offset;
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentRange = size == 0
            ? new ContentRangeHeaderValue(0) { Unit = "bytes" }
            : new ContentRangeHeaderValue(offset, size - 1, size);

        using var response = await http.SendAsync(request, stall.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new UploadRejectedException("The server no longer wants this file.");
        if (response.StatusCode == HttpStatusCode.Conflict) return false; // offset moved; ask again
        response.EnsureSuccessStatusCode();
        return response.Headers.TryGetValues(AgentProtocol.UploadOffsetHeader, out var values)
            && long.TryParse(values.FirstOrDefault(), out var held) && held >= size;
    }

    // Counts bytes as HttpClient reads them, for the progress callback (at most ~4 times a second).
    private sealed class ProgressStream(
        Stream inner, long start, long total, Action<long, long, double>? progress, StallWatch stall) : Stream
    {
        private readonly Stopwatch _timer = Stopwatch.StartNew();
        private long _sent;
        private long _lastReport;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var read = await inner.ReadAsync(buffer, ct);
            _sent += read;
            stall.Moved();
            if (progress is not null && (_timer.ElapsedMilliseconds - _lastReport > 250 || read == 0))
            {
                _lastReport = _timer.ElapsedMilliseconds;
                progress(start + _sent, total, _sent / Math.Max(_timer.Elapsed.TotalSeconds, 0.001));
            }
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => total - start;
        public override long Position { get => _sent; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>
/// Cancels <see cref="Token"/> once nothing has moved for the timeout. HttpClient reads the body as the socket
/// takes it, so a dead connection stops the reads; the wait for the answer after the last byte is covered too.
/// </summary>
internal sealed class StallWatch : IDisposable
{
    private readonly CancellationTokenSource _cts;
    private readonly TimeSpan _timeout;
    private readonly Timer _timer;
    private long _lastMove = Environment.TickCount64;

    public StallWatch(TimeSpan timeout, CancellationToken ct)
    {
        _timeout = timeout;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var every = TimeSpan.FromTicks(Math.Max(timeout.Ticks / 4, TimeSpan.FromMilliseconds(10).Ticks));
        _timer = new Timer(_ => Check(), null, every, every);
    }

    public CancellationToken Token => _cts.Token;

    public void Moved() => Interlocked.Exchange(ref _lastMove, Environment.TickCount64);

    private void Check()
    {
        if (Environment.TickCount64 - Interlocked.Read(ref _lastMove) <= _timeout.TotalMilliseconds) return;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        _timer.Dispose();
        _cts.Dispose();
    }
}

/// <summary>The server refused a file (its rip is no longer running there).</summary>
public sealed class UploadRejectedException(string message) : Exception(message);
