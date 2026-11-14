using Riparr.Core.Util;

namespace Riparr.Tests;

// The pre-rip free-space rule shared by the server's library check and an agent's staging check.
public class FreeSpaceCheckTests
{
    private const long Gb = 1024L * 1024 * 1024;

    [Fact]
    public void Fits_when_the_disc_in_flight_rips_and_the_floor_all_fit()
    {
        Assert.Null(FreeSpaceCheck.Error(100 * Gb, 40 * Gb, 30 * Gb, 30 * Gb, "D:\\"));
    }

    [Fact]
    public void Unknown_free_space_never_blocks()
    {
        Assert.Null(FreeSpaceCheck.Error(null, 40 * Gb, 0, 0, "D:\\"));
    }

    [Fact]
    public void Server_message_keeps_its_wording()
    {
        Assert.Equal(
            "Not enough free space on D:\\: this disc needs 40.0 GB, another 30.0 GB is still ripping to this volume, "
            + "and a 5.0 GB minimum-free floor is set — but only 60.0 GB is free. Free up space or lower the minimum free space in Settings.",
            FreeSpaceCheck.Error(60 * Gb, 40 * Gb, 30 * Gb, 5 * Gb, "D:\\"));
        Assert.Equal(
            "Not enough free space on D:\\: this disc needs 40.0 GB — but only 10.0 GB is free. Free up space.",
            FreeSpaceCheck.Error(10 * Gb, 40 * Gb, 0, 0, "D:\\"));
    }

    [Fact]
    public void Agent_message_names_the_pc_and_where_its_floor_is_set()
    {
        var msg = FreeSpaceCheck.Error(30 * Gb, 25 * Gb, 0, 20 * Gb, "Laptop (C:)", "the minimum free space in Laptop's Riparr Agent settings");
        Assert.StartsWith("Not enough free space on Laptop (C:): this disc needs 25.0 GB", msg);
        Assert.EndsWith("or lower the minimum free space in Laptop's Riparr Agent settings.", msg);
    }
}
