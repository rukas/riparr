using SkiaSharp;

namespace Riparr.Infrastructure.Covers;

/// <summary>Image loading shared by the cover store and the barcode reader: decode any format Skia knows, and
/// turn it upright — phones save photos sideways with an EXIF note saying how to rotate them.</summary>
internal static class SkiaImages
{
    /// <summary>The decoded, upright image, or null when the bytes aren't an image.</summary>
    public static SKBitmap? LoadUpright(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec is null) return null;

        var decoded = SKBitmap.Decode(codec);
        if (decoded is null) return null;
        var origin = codec.EncodedOrigin;
        if (origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default) return decoded;

        using (decoded)
            return Orient(decoded, origin);
    }

    /// <summary>A copy scaled so neither side exceeds <paramref name="maxEdge"/>; the same image when it's smaller.</summary>
    public static SKBitmap FitWithin(SKBitmap source, int maxEdge)
    {
        var longest = Math.Max(source.Width, source.Height);
        if (longest <= maxEdge) return source.Copy();
        var scale = (double)maxEdge / longest;
        return ScaleTo(source, (int)Math.Round(source.Width * scale), (int)Math.Round(source.Height * scale));
    }

    /// <summary>A copy scaled to <paramref name="width"/>, keeping the aspect ratio.</summary>
    public static SKBitmap ScaleToWidth(SKBitmap source, int width) =>
        width >= source.Width
            ? source.Copy()
            : ScaleTo(source, width, Math.Max(1, (int)Math.Round(source.Height * (double)width / source.Width)));

    private static SKBitmap ScaleTo(SKBitmap source, int width, int height)
    {
        var scaled = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(scaled);
        using var image = SKImage.FromBitmap(source);
        canvas.DrawImage(image, new SKRect(0, 0, width, height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        return scaled;
    }

    /// <summary>JPEG bytes, with any transparency flattened onto white (JPEG has no alpha). Skia writes no
    /// EXIF, so the photo's location and camera details are dropped.</summary>
    public static byte[] EncodeJpeg(SKBitmap bitmap, int quality)
    {
        using var flat = new SKBitmap(new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(flat))
        using (var source = SKImage.FromBitmap(bitmap))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawImage(source, 0, 0, SKSamplingOptions.Default);
        }
        using var image = SKImage.FromBitmap(flat);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
        return data.ToArray();
    }

    /// <summary>The image's brightness, one byte per pixel, row by row.</summary>
    public static byte[] Luminance(SKBitmap bitmap)
    {
        using var gray = new SKBitmap(new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Gray8, SKAlphaType.Opaque));
        if (!bitmap.CopyTo(gray, SKColorType.Gray8))
            throw new InvalidOperationException("Couldn't convert the image to greyscale.");
        var pixels = new byte[bitmap.Width * bitmap.Height];
        var span = gray.GetPixelSpan();
        for (var y = 0; y < gray.Height; y++)
            span.Slice(y * gray.RowBytes, gray.Width).CopyTo(pixels.AsSpan(y * gray.Width, gray.Width));
        return pixels;
    }

    // Draw the photo onto a canvas transformed the way its EXIF orientation says. Canvas calls apply to the
    // drawn points last-first, so each case reads bottom-up as "flip, then rotate, then move into view".
    private static SKBitmap Orient(SKBitmap source, SKEncodedOrigin origin)
    {
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var width = swap ? source.Height : source.Width;
        var height = swap ? source.Width : source.Height;
        var result = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(result);
        switch (origin)
        {
            case SKEncodedOrigin.TopRight: // mirrored
                canvas.Translate(width, 0);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.BottomRight: // upside down
                canvas.Translate(width, height);
                canvas.RotateDegrees(180);
                break;
            case SKEncodedOrigin.BottomLeft: // upside down, mirrored
                canvas.Translate(0, height);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftTop: // transposed
                canvas.RotateDegrees(90);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.RightTop: // a portrait phone photo: turn a quarter clockwise
                canvas.Translate(width, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom: // transverse
                canvas.Translate(width, height);
                canvas.RotateDegrees(90);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.LeftBottom: // turn a quarter anticlockwise
                canvas.Translate(0, height);
                canvas.RotateDegrees(270);
                break;
        }
        using var image = SKImage.FromBitmap(source);
        canvas.DrawImage(image, 0, 0, SKSamplingOptions.Default);
        return result;
    }
}
