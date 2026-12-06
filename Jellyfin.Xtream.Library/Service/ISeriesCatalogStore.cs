using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Service.Models;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Loads and persists provider-specific lightweight series catalogs.
/// </summary>
public interface ISeriesCatalogStore
{
    /// <summary>
    /// Loads a previously stored lightweight series catalog.
    /// </summary>
    /// <param name="providerKey">Provider key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The stored catalog, or null when none is available.</returns>
    Task<SeriesCatalogSnapshot?> LoadAsync(
        string providerKey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically saves a lightweight series catalog.
    /// </summary>
    /// <param name="snapshot">Catalog to save.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task SaveAsync(
        SeriesCatalogSnapshot snapshot,
        CancellationToken cancellationToken = default);
}
