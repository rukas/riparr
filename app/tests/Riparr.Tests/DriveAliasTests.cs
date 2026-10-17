using Riparr.Infrastructure.Configuration;
using Riparr.Infrastructure.Drives;

namespace Riparr.Tests;

// Hardware-id construction per platform, the VPD serial parser, and the alias store's round trip.
public class DriveAliasTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));

    private static string? One(string? model, string? serial, string? path) =>
        Assert.Single(DriveHardwareId.Assign([new(model, serial, path)]));

    [Fact]
    public void Id_prefers_model_and_serial_with_whitespace_tidied()
    {
        Assert.Equal("PIONEER BD-RW BDR-S13U USB Device#DD564198338A1",
            One(" PIONEER BD-RW   BDR-S13U USB Device ", " DD564198338A1 ", DriveHardwareId.PnpPath(@"USBSTOR\CDROM&VEN_PIONEER\8&F19C815&0")));
    }

    [Fact]
    public void Id_falls_back_to_the_device_path_without_a_serial()
    {
        Assert.Equal(@"pnp:USBSTOR\CDROM&VEN_HL-DT-ST\7&1F&0", One("HL-DT-ST BD-RE", " ", DriveHardwareId.PnpPath(@"USBSTOR\CDROM&VEN_HL-DT-ST\7&1F&0")));
        Assert.Equal("by-id:ata-HL-DT-ST_BD-RE_WH16NS40_K9OF5H1", One("BD-RE WH16NS40", null, DriveHardwareId.ByIdPath("ata-HL-DT-ST_BD-RE_WH16NS40_K9OF5H1")));
        Assert.Null(One("HL-DT-ST BD-RE", null, DriveHardwareId.PnpPath(null)));
    }

    [Fact]
    public void Identical_drives_sharing_an_enclosure_serial_use_their_device_paths()
    {
        // Cheap USB bridges report one serial for every unit; the model alone tells different drives apart...
        var ids = DriveHardwareId.Assign([
            new("PIONEER BDR-S13U", "DD564198338A1", "pnp:A"),
            new("ATAPI iHAS124 F", "DD564198338A1", "pnp:B"),
            // ...but two of the same model don't, so those fall back to where they're plugged in.
            new("ATAPI iHAS124 F", "DD564198338A1", "pnp:C"),
        ]);
        Assert.Equal(["PIONEER BDR-S13U#DD564198338A1", "pnp:B", "pnp:C"], ids);
    }

    [Fact]
    public void Pnp_device_id_yields_bus_vendor_product_and_revision()
    {
        Assert.Equal(("USB", "PIONEER", "BD-RW BDR-S13U", "1.03"),
            DriveHardwareId.ParsePnpDeviceId(@"USBSTOR\CDROM&VEN_PIONEER&PROD_BD-RW___BDR-S13U&REV_1.03\8&F19C815&0&DD564198338A1&0"));
        Assert.Equal(("SATA / SCSI", "HL-DT-ST", "BD-RE WH16NS40", "1.05"),
            DriveHardwareId.ParsePnpDeviceId(@"SCSI\CDROM&VEN_HL-DT-ST&PROD_BD-RE__WH16NS40&REV_1.05\5&2A1B&0&010000"));
        Assert.Equal(default, DriveHardwareId.ParsePnpDeviceId(null));
    }

    [Fact]
    public void Linux_connection_comes_from_the_sysfs_path()
    {
        Assert.Equal("USB", DriveHardwareId.LinuxConnection("/sys/devices/pci0000:00/0000:00:14.0/usb2/2-1/2-1:1.0/host6/target6:0:0/6:0:0:0/block/sr0"));
        Assert.Equal("SATA", DriveHardwareId.LinuxConnection("/sys/devices/pci0000:00/0000:00:17.0/ata3/host2/target2:0:0/2:0:0:0/block/sr1"));
        Assert.Null(DriveHardwareId.LinuxConnection("/sys/devices/virtual/block/sr0"));
    }

    [Fact]
    public void Serials_reported_by_more_than_one_drive_are_flagged()
    {
        Assert.Equal([true, true, false, false], DriveHardwareId.SharedSerials([
            new("PIONEER BDR-S13U", "DD564198338A1", null),
            new("ATAPI iHAS124 F", "dd564198338a1", null),
            new("HL-DT-ST BD-RE", "K9OF5H1", null),
            new("HL-DT-ST BD-RE", null, null),
        ]));
    }

    [Fact]
    public void Vpd_unit_serial_is_read_past_the_header_and_trimmed()
    {
        byte[] page = [0x05, 0x80, 0x00, 0x0A, .. "  K9OF5H1 "u8.ToArray()];
        Assert.Equal("K9OF5H1", DriveHardwareId.ParseVpdUnitSerial(page));
    }

    [Fact]
    public void Vpd_page_that_isnt_0x80_or_is_blank_has_no_serial()
    {
        Assert.Null(DriveHardwareId.ParseVpdUnitSerial([0x05, 0x83, 0x00, 0x02, 0x41, 0x42]));
        Assert.Null(DriveHardwareId.ParseVpdUnitSerial([0x05, 0x80, 0x00, 0x03, 0x20, 0x20, 0x00]));
        Assert.Null(DriveHardwareId.ParseVpdUnitSerial([0x05, 0x80]));
    }

    [Fact]
    public void Aliases_round_trip_and_persist_across_store_instances()
    {
        // Colons are fine here: the id is a column, not a configuration key.
        const string id = @"pnp:SCSI\CDROM&VEN_ASUS:1";
        SqliteDriveAliasStore.ForDataPath(_dataDir).Set(id, "  Living room ");

        var reopened = SqliteDriveAliasStore.ForDataPath(_dataDir);
        Assert.Equal("Living room", reopened.GetAll()[id]);
        Assert.Equal("Living room", reopened.GetAll()[id.ToLowerInvariant()]);

        reopened.Set(id, "Office");
        Assert.Equal("Office", Assert.Single(reopened.GetAll()).Value);

        reopened.Set(id, "");
        Assert.Empty(SqliteDriveAliasStore.ForDataPath(_dataDir).GetAll());
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dataDir)) Directory.Delete(_dataDir, recursive: true); }
        catch { /* best-effort temp cleanup */ }
    }
}
