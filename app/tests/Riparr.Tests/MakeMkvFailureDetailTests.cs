using Riparr.Core.Parsing;

namespace Riparr.Tests;

// A failed scan or rip reports what MakeMKV said last, not just its exit code.
public class MakeMkvFailureDetailTests
{
    [Fact]
    public void Keeps_the_last_messages_and_ignores_progress_lines()
    {
        var detail = new MakeMkvFailureDetail();
        foreach (var line in new[]
                 {
                     "MSG:1005,0,1,\"MakeMKV v1.18.1 win(x64-release) started\",\"%1 started\",\"MakeMKV v1.18.1\"",
                     "PRGV:10,20,65536",
                     "MSG:5003,0,2,\"Saving 1 titles into directory file://D:/out\",\"Saving %1 titles\",\"1\",\"file://D:/out\"",
                     "MSG:2003,0,3,\"Error 'Scsi error - MEDIUM ERROR:L-EC UNCORRECTABLE ERROR' occurred while reading '/BDMV/STREAM/00001.m2ts' at offset '1234'\",\"%1\",\"x\"",
                     "MSG:5003,0,0,\"Failed to save title 0 to file D:/out/title_t00.mkv\",\"%1\"",
                     "MSG:5004,0,2,\"0 titles saved, 1 failed\",\"%1 titles saved, %2 failed\",\"0\",\"1\"",
                 })
        {
            detail.Observe(line);
        }

        var message = detail.Append("MakeMKV ripping failed for title 0. Exit code: 1.");

        Assert.StartsWith("MakeMKV ripping failed for title 0. Exit code: 1. Error 'Scsi error - MEDIUM ERROR", message);
        Assert.Contains("Failed to save title 0", message);
        Assert.EndsWith("0 titles saved, 1 failed", message);
        Assert.DoesNotContain("started", message);
    }

    [Fact]
    public void Repeated_messages_are_kept_once()
    {
        var detail = new MakeMkvFailureDetail();
        for (var i = 0; i < 4; i++) detail.Observe("MSG:2003,0,1,\"Read error\",\"%1\"");

        Assert.Equal("Read error", detail.Describe());
    }

    [Fact]
    public void Stderr_is_included_and_long_output_is_cut()
    {
        var detail = MakeMkvFailureDetail.From("MSG:5010,0,0,\"Failed to open disc\",\"Failed to open disc\"\r\n");

        Assert.Equal("Failed to open disc libdriveio: no such device", detail.Describe("libdriveio: no such device\n"));
        Assert.True(new MakeMkvFailureDetail(maxLength: 20).Append("x", new string('e', 500)).Length < 30);
    }

    [Fact]
    public void Nothing_said_leaves_the_summary_as_it_was()
    {
        Assert.Equal("MakeMKV failed to read disc. Exit code: 1.",
            new MakeMkvFailureDetail().Append("MakeMKV failed to read disc. Exit code: 1."));
        Assert.Null(MakeMkvFailureDetail.MessageText("TINFO:0,2,0,\"Title\""));
    }
}
