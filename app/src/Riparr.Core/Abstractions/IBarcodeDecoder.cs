namespace Riparr.Core.Abstractions;

/// <summary>Reads a retail barcode (UPC-A, UPC-E, EAN-13, EAN-8) from a photo.</summary>
public interface IBarcodeDecoder
{
    /// <summary>The barcode's digits, or null when none could be read.</summary>
    string? Decode(byte[] image);
}
