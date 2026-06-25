using Ripper.Core.Models;

namespace Ripper.Core.Abstractions;

/// <summary>
/// Holds rip jobs so the UI can list and inspect them. In-memory for now (swappable for SQLite
/// history later).
/// </summary>
public interface IRipJobStore
{
    void Add(RipJob job);
    RipJob? Get(Guid id);
    IReadOnlyList<RipJob> GetAll();
}
