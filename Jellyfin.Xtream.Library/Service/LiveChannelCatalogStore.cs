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

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Service.Models;
using MediaBrowser.Controller;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Persists versioned raw Live TV catalogs separately for each provider.
/// </summary>
public sealed partial class LiveChannelCatalogStore : ILiveChannelCatalogStore
{
    private static readonly SemaphoreSlim FileLock = new(1, 1);

    private readonly IServerApplicationPaths _appPaths;
    private readonly ILogger<LiveChannelCatalogStore> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LiveChannelCatalogStore"/> class.
    /// </summary>
    /// <param name="appPaths">Jellyfin application paths.</param>
    /// <param name="logger">Logger.</param>
    public LiveChannelCatalogStore(IServerApplicationPaths appPaths, ILogger<LiveChannelCatalogStore> logger)
    {
        _appPaths = appPaths;
        _logger = logger;
    }

    /// <summary>
    /// Gets the on-disk path for one provider catalog.
    /// </summary>
    /// <param name="providerKey">A 64-character lowercase SHA-256 provider key.</param>
    /// <returns>The catalog path.</returns>
    internal string GetPath(string providerKey)
    {
        if (!ProviderKeyRegex().IsMatch(providerKey))
        {
            throw new ArgumentException("Provider key must be a SHA-256 hex digest.", nameof(providerKey));
        }

        return Path.Combine(
            _appPaths.DataPath,
            "xtream-library",
            "live-tv-catalog",
            $"provider-{providerKey}",
            "catalog.json");
    }

    /// <inheritdoc />
    public async Task<LiveChannelCatalogSnapshot?> LoadAsync(
        string providerKey,
        CancellationToken cancellationToken = default)
    {
        var path = GetPath(providerKey);
        await FileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
                var snapshot = JsonConvert.DeserializeObject<LiveChannelCatalogSnapshot>(json);
                if (!IsValid(snapshot, providerKey))
                {
                    _logger.LogWarning("Live TV catalog at {Path} is invalid or has an unsupported version", path);
                    return null;
                }

                return snapshot;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Failed to read Live TV catalog at {Path}; treating it as missing", path);
                return null;
            }
        }
        finally
        {
            FileLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task SaveAsync(
        LiveChannelCatalogSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var path = GetPath(snapshot.ProviderKey);
        if (!IsValid(snapshot, snapshot.ProviderKey))
        {
            throw new ArgumentException("Catalog is invalid or has an unsupported version.", nameof(snapshot));
        }

        await FileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? tempPath = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = Path.GetDirectoryName(path)
                ?? throw new InvalidOperationException("Could not resolve the Live TV catalog directory.");
            Directory.CreateDirectory(directory);

            var json = JsonConvert.SerializeObject(snapshot, Formatting.Indented);
            tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, path, overwrite: true);
            tempPath = null;
        }
        finally
        {
            try
            {
                if (tempPath is not null && File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            finally
            {
                FileLock.Release();
            }
        }
    }

    private static bool IsValid(LiveChannelCatalogSnapshot? snapshot, string providerKey)
        => snapshot is not null
            && snapshot.Version == LiveChannelCatalogSnapshot.CurrentVersion
            && string.Equals(snapshot.ProviderKey, providerKey, StringComparison.Ordinal)
            && snapshot.Categories is not null
            && snapshot.Channels is not null
            && snapshot.Categories.All(pair => pair.Value is not null && pair.Key == pair.Value.CategoryId)
            && snapshot.Channels.All(pair => pair.Value is not null && pair.Key == pair.Value.StreamId);

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderKeyRegex();
}
