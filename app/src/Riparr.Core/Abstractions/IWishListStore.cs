using Riparr.Core.Library;

namespace Riparr.Core.Abstractions;

/// <summary>Stores the wish list's own entries (SQLite, alongside releases). Plex Watchlist items aren't stored here
/// unless they've been edited or ticked in Riparr, which makes a local entry that overrides the Plex one.</summary>
public interface IWishListStore
{
    Task<IReadOnlyList<WishItem>> GetAllAsync(CancellationToken ct = default);
    Task<WishItem?> GetAsync(Guid id, CancellationToken ct = default);
    Task SaveAsync(WishItem item, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
}
