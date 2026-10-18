using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using QRCoder;

namespace Riparr.Web.Services;

/// <summary>
/// Links for opening a Riparr page on a phone, and their QR codes. The link uses the address the browser has
/// open — so it points at the VPN or LAN name you use — except when that's <c>localhost</c>, which means
/// nothing on a phone: then this machine's LAN address is put in its place.
/// </summary>
public static class PhoneLinks
{
    public static string For(string baseUri, string relativePath)
    {
        var builder = new UriBuilder(baseUri);
        if (IsLoopback(builder.Host) && LanAddress() is { } lan) builder.Host = lan;
        return new Uri(builder.Uri, relativePath).ToString();
    }

    /// <summary>A PNG QR code of <paramref name="text"/> as a <c>data:</c> URI, ready for an <c>img</c>.</summary>
    public static string QrDataUri(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data).GetGraphic(6);
        return $"data:image/png;base64,{Convert.ToBase64String(png)}";
    }

    private static bool IsLoopback(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));

    // The IPv4 address of a connected interface that has a gateway — the one other devices on the LAN reach.
    private static string? LanAddress()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                    && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .Select(n => n.GetIPProperties())
                .Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                    && !g.Address.Equals(IPAddress.Any)))
                .SelectMany(p => p.UnicastAddresses)
                .Select(a => a.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                ?.ToString();
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }
}
