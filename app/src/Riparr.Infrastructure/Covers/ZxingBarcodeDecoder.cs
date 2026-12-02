using Riparr.Core.Abstractions;
using ZXing;
using ZXing.Common;

namespace Riparr.Infrastructure.Covers;

/// <summary>
/// Reads retail barcodes with ZXing.Net. The photo is decoded with SkiaSharp (any format a phone produces),
/// turned upright and reduced to greyscale, then handed to ZXing as raw luminance - so no image binding package
/// is needed. Tries the photo at a working size first, then smaller and larger (a barcode filling a
/// 12-megapixel frame often reads better scaled down; a small one in the corner, less so).
/// </summary>
public sealed class ZxingBarcodeDecoder : IBarcodeDecoder
{
    private static readonly int[] Widths = [1600, 900, 2400];

    private static readonly DecodingOptions Options = new()
    {
        PossibleFormats = [BarcodeFormat.UPC_A, BarcodeFormat.UPC_E, BarcodeFormat.EAN_13, BarcodeFormat.EAN_8],
        TryHarder = true,
        TryInverted = true,
    };

    public string? Decode(byte[] image)
    {
        if (image.Length == 0) return null;
        using var source = SkiaImages.LoadUpright(image);
        if (source is null) return null;

        foreach (var width in Widths.Select(w => Math.Min(w, source.Width)).Distinct())
        {
            using var scaled = SkiaImages.ScaleToWidth(source, width);
            if (Read(scaled) is { } code) return code;
        }
        return null;
    }

    private static string? Read(SkiaSharp.SKBitmap image)
    {
        var reader = new BarcodeReaderGeneric { AutoRotate = true, Options = Options };
        var luminance = new RGBLuminanceSource(SkiaImages.Luminance(image), image.Width, image.Height, RGBLuminanceSource.BitmapFormat.Gray8);
        var result = reader.Decode(luminance);
        return result?.Text is { Length: > 0 } text && text.All(char.IsAsciiDigit) ? text : null;
    }
}
