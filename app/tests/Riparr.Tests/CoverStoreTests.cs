using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Covers;
using Riparr.Infrastructure.Releases;
using SkiaSharp;
using ZXing;
using ZXing.Common;

namespace Riparr.Tests;

// Cover photos on disk (upright, scaled, JPEG), the start-up move of inline covers into files, and reading
// barcodes from photos.
public class CoverStoreTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));
    private readonly FileCoverStore _covers;

    public CoverStoreTests() =>
        _covers = new FileCoverStore(TestOptionsMonitor.Of(new RiparrOptions { DataPath = _dataDir }));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task A_big_photo_is_stored_as_a_smaller_jpeg()
    {
        var id = Guid.NewGuid();
        var url = await _covers.SaveAsync(id, CoverSide.Front, new MemoryStream(Png(3000, 4000, SKColors.Red)));

        Assert.True(CoverUrls.TryParseLocal(url, out var parsed, out var side));
        Assert.Equal((id, CoverSide.Front), (parsed, side));
        using var saved = SKBitmap.Decode(_covers.GetPath(id, CoverSide.Front));
        Assert.Equal((1500, 2000), (saved.Width, saved.Height));
        using var codec = SKCodec.Create(_covers.GetPath(id, CoverSide.Front));
        Assert.Equal(SKEncodedImageFormat.Jpeg, codec.EncodedFormat);
        Assert.Null(_covers.GetPath(id, CoverSide.Back));
        Assert.Equal([id], _covers.ListReleases());
    }

    [Fact]
    public async Task A_sideways_phone_photo_is_turned_upright()
    {
        // A landscape JPEG whose EXIF says "rotate a quarter turn clockwise" — how phones save portrait photos.
        var jpeg = WithExifOrientation(Jpeg(400, 300), orientation: 6);

        var id = Guid.NewGuid();
        await _covers.SaveAsync(id, CoverSide.Back, new MemoryStream(jpeg));

        using var saved = SKBitmap.Decode(_covers.GetPath(id, CoverSide.Back));
        Assert.Equal((300, 400), (saved.Width, saved.Height));
    }

    [Fact]
    public async Task Something_that_isnt_an_image_is_refused()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _covers.SaveAsync(Guid.NewGuid(), CoverSide.Front, new MemoryStream("not an image"u8.ToArray())));
    }

    [Fact]
    public async Task Reads_stored_and_inline_covers_but_not_remote_ones()
    {
        var id = Guid.NewGuid();
        var url = await _covers.SaveAsync(id, CoverSide.Front, new MemoryStream(Png(10, 10, SKColors.Blue)));

        Assert.NotNull(await _covers.ReadAsync(url));
        Assert.Equal([1, 2, 3], await _covers.ReadAsync("data:image/png;base64,AQID"));
        Assert.Null(await _covers.ReadAsync("https://thediscdb.com/images/x.jpg"));
        Assert.Null(await _covers.ReadAsync(CoverUrls.Local(Guid.NewGuid(), CoverSide.Front, DateTimeOffset.UtcNow)));
    }

    [Fact]
    public async Task Inline_covers_move_into_files_and_orphans_are_removed()
    {
        var store = new SqliteReleaseStore(TestOptionsMonitor.Of(new RiparrOptions { DataPath = _dataDir }), NullLogger<SqliteReleaseStore>.Instance);
        var release = new Release
        {
            MediaTitle = "Heat",
            MediaFolder = "Heat (1995)",
            CoverUrl = "data:image/png;base64," + Convert.ToBase64String(Png(20, 30, SKColors.Green)),
            BackCoverUrl = "https://example.com/back.jpg",
        };
        await store.UpsertAsync(release);
        var orphan = Guid.NewGuid();
        await _covers.SaveAsync(orphan, CoverSide.Front, new MemoryStream(Png(5, 5, SKColors.Black)));

        await new CoverMaintenanceWorker(store, _covers, NullLogger<CoverMaintenanceWorker>.Instance).RunOnceAsync(CancellationToken.None);

        var moved = (await store.GetAsync(release.Id))!;
        Assert.True(CoverUrls.IsLocal(moved.CoverUrl));
        Assert.NotNull(_covers.GetPath(release.Id, CoverSide.Front));
        Assert.Equal("https://example.com/back.jpg", moved.BackCoverUrl); // remote covers stay remote
        Assert.Equal([release.Id], _covers.ListReleases());
    }

    [Fact]
    public async Task A_photo_its_release_no_longer_uses_is_deleted()
    {
        var store = new SqliteReleaseStore(TestOptionsMonitor.Of(new RiparrOptions { DataPath = _dataDir }), NullLogger<SqliteReleaseStore>.Instance);
        var release = new Release { MediaTitle = "Heat", MediaFolder = "Heat (1995)" };
        await store.UpsertAsync(release);
        var front = await _covers.SaveAsync(release.Id, CoverSide.Front, new MemoryStream(Png(5, 5, SKColors.Red)));
        await _covers.SaveAsync(release.Id, CoverSide.Back, new MemoryStream(Png(5, 5, SKColors.Blue)));
        // The back photo was replaced by a remote image; the front is still in use.
        await store.UpdateAsync(release.Id, r => { r.CoverUrl = front; r.BackCoverUrl = "https://example.com/back.jpg"; });

        await new CoverMaintenanceWorker(store, _covers, NullLogger<CoverMaintenanceWorker>.Instance).RunOnceAsync(CancellationToken.None);

        Assert.NotNull(_covers.GetPath(release.Id, CoverSide.Front));
        Assert.Null(_covers.GetPath(release.Id, CoverSide.Back));
    }

    [Theory]
    [InlineData(BarcodeFormat.UPC_A, "012569828704", 0)]
    [InlineData(BarcodeFormat.EAN_13, "5051892002271", 0)]
    [InlineData(BarcodeFormat.UPC_A, "883929452576", 90)] // the box held sideways
    public void Reads_a_barcode_from_a_photo(BarcodeFormat format, string code, int rotation)
    {
        var photo = BarcodePhoto(format, code, rotation);

        Assert.Equal(code, new ZxingBarcodeDecoder().Decode(photo));
    }

    [Fact]
    public void A_photo_without_a_barcode_reads_as_nothing()
    {
        Assert.Null(new ZxingBarcodeDecoder().Decode(Png(800, 600, SKColors.White)));
        Assert.Null(new ZxingBarcodeDecoder().Decode("nope"u8.ToArray()));
    }

    // ---- Test images ----

    private static byte[] Png(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(SKEncodedImageFormat.Png, 100).ToArray();
    }

    private static byte[] Jpeg(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.Orange);
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(SKEncodedImageFormat.Jpeg, 90).ToArray();
    }

    // A barcode on a white "box", drawn into a larger photo the way a phone would frame it.
    private static byte[] BarcodePhoto(BarcodeFormat format, string code, int rotation)
    {
        var writer = new BarcodeWriterPixelData
        {
            Format = format,
            Options = new EncodingOptions { Width = 600, Height = 300, Margin = 20 },
        };
        var pixels = writer.Write(code);
        using var barcode = new SKBitmap(new SKImageInfo(pixels.Width, pixels.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        System.Runtime.InteropServices.Marshal.Copy(pixels.Pixels, 0, barcode.GetPixels(), pixels.Pixels.Length);

        var swap = rotation is 90 or 270;
        using var photo = new SKBitmap(swap ? 1000 : 1400, swap ? 1400 : 1000);
        using (var canvas = new SKCanvas(photo))
        using (var image = SKImage.FromBitmap(barcode))
        {
            canvas.Clear(new SKColor(200, 190, 170));
            canvas.Translate(photo.Width / 2f, photo.Height / 2f);
            canvas.RotateDegrees(rotation);
            canvas.DrawImage(image, -barcode.Width / 2f, -barcode.Height / 2f, SKSamplingOptions.Default);
        }
        using var encoded = SKImage.FromBitmap(photo);
        return encoded.Encode(SKEncodedImageFormat.Jpeg, 90).ToArray();
    }

    // Insert a minimal EXIF block (APP1, big-endian TIFF, one Orientation tag) right after the JPEG's SOI marker.
    private static byte[] WithExifOrientation(byte[] jpeg, ushort orientation)
    {
        byte[] tiff =
        [
            (byte)'M', (byte)'M', 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08, // header, IFD at offset 8
            0x00, 0x01,                                               // one entry
            0x01, 0x12, 0x00, 0x03, 0x00, 0x00, 0x00, 0x01,           // Orientation, SHORT, count 1
            (byte)(orientation >> 8), (byte)orientation, 0x00, 0x00,  // value
            0x00, 0x00, 0x00, 0x00,                                   // no next IFD
        ];
        byte[] header = [(byte)'E', (byte)'x', (byte)'i', (byte)'f', 0x00, 0x00];
        var length = 2 + header.Length + tiff.Length;
        var app1 = new List<byte> { 0xFF, 0xE1, (byte)(length >> 8), (byte)length };
        app1.AddRange(header);
        app1.AddRange(tiff);
        return [.. jpeg[..2], .. app1, .. jpeg[2..]];
    }
}
