using Riparr.Core.Abstractions;
using Riparr.Core.Models;

namespace Riparr.Infrastructure.Mock;

/// <summary>
/// Mock-mode drive service: the virtual drives come from the fixture, and the disc structure is the
/// fixture's file list (so <see cref="Core.Hashing.DiscContentHasher"/> yields the hash the fixture
/// stamped on the matching DiscDB disc → correct per-disc title mapping). Eject is a no-op.
/// </summary>
public sealed class MockDriveService(MockFixtureProvider fixtures) : IDriveService
{
    public Task<IReadOnlyList<OpticalDrive>> ListDrivesAsync(CancellationToken ct = default)
    {
        // Fixture drives always carry a disc, so the insertion monitor sees media at startup and
        // auto-scans them — the mock-mode demo of the "insert a disc" flow.
        IReadOnlyList<OpticalDrive> drives = fixtures.Fixture.Drives
            .Select(d => new OpticalDrive(d.Index, d.Name, d.Description, HasMedia: true, HardwareId: $"MOCK#{d.Index}",
                Hardware: new DriveHardwareInfo("MOCK", "BD-RE", "1.00", $"MOCK{d.Index:000}", Connection: "Virtual",
                    DevicePath: $@"MOCK\CDROM&VEN_MOCK&PROD_BD-RE\{d.Index}")))
            .ToList();
        return Task.FromResult(drives);
    }

    public Task<DiscStructure?> ReadDiscStructureAsync(int driveIndex, CancellationToken ct = default)
    {
        var disc = Find(driveIndex)?.Disc;
        if (disc is null || disc.Structure.Count == 0)
            return Task.FromResult<DiscStructure?>(null);

        var mediaType = disc.Type.Contains("DVD", StringComparison.OrdinalIgnoreCase)
            ? DiscMediaType.Dvd
            : DiscMediaType.BluRay;
        var files = disc.Structure.Select(f => new DiscFile(f.Path, f.Size)).ToList();
        return Task.FromResult<DiscStructure?>(new DiscStructure(mediaType, files));
    }

    public Task EjectAsync(int driveIndex, CancellationToken ct = default) => Task.CompletedTask;

    private MockDriveFixture? Find(int driveIndex) =>
        fixtures.Fixture.Drives.FirstOrDefault(d => d.Index == driveIndex);
}
