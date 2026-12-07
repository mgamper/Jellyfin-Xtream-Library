// Copyright (C) 2024  Roland Breitschaft

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License
// as published by the Free Software Foundation, either version 3 of the License,
// or (at your option) any later version.

// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.

// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Service.Models;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Loads and atomically persists provider-specific raw Live TV catalogs.
/// </summary>
public interface ILiveChannelCatalogStore
{
    /// <summary>
    /// Loads a provider catalog, returning null when it is missing or invalid.
    /// </summary>
    /// <param name="providerKey">The stable provider identity hash.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The valid catalog, or null when none is available.</returns>
    Task<LiveChannelCatalogSnapshot?> LoadAsync(
        string providerKey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically writes one provider catalog.
    /// </summary>
    /// <param name="snapshot">Catalog to persist.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task SaveAsync(
        LiveChannelCatalogSnapshot snapshot,
        CancellationToken cancellationToken = default);
}
