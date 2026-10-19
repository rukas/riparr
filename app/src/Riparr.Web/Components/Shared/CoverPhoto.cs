namespace Riparr.Web.Components.Shared;

/// <summary>A box photo from the crop step: the cropped JPEG to save, and (when asked for) the whole upright photo to
/// read a barcode from, so a tight crop can't cut the barcode off.</summary>
public sealed record CoverPhoto(byte[] Cropped, byte[]? Uncropped);
