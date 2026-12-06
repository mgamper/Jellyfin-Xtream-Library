using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Service.Models;
using MediaBrowser.Controller;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Persists the lightweight provider series catalog used for local searching.
/// </summary>
public class SeriesCatalogStore : ISeriesCatalogStore
{
    private readonly IServerApplicationPaths _appPaths;
    private readonly ILogger<SeriesCatalogStore> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SeriesCatalogStore"/> class.
    /// </summary>
    /// <param name="appPaths">Jellyfin application paths.</param>
    /// <param name="logger">Logger.</param>
    public SeriesCatalogStore(
        IServerApplicationPaths appPaths,
        ILogger<SeriesCatalogStore> logger)
    {
        _appPaths = appPaths;
        _logger = logger;
    }

    /// <summary>
    /// Gets the catalog path for one provider.
    /// </summary>
    /// <param name="providerKey">Provider key from <see cref="SnapshotService.BuildProviderKey"/>.</param>
    /// <returns>Absolute catalog path.</returns>
    internal string GetPath(string providerKey)
        => Path.Combine(
            _appPaths.DataPath,
            "xtream-library",
            ".catalogs",
            $"provider-{providerKey}",
            "series.json");

    /// <summary>
    /// Loads a previously stored lightweight series catalog.
    /// </summary>
    /// <param name="providerKey">Provider key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The stored catalog, or null when none is available.</returns>
    public async Task<SeriesCatalogSnapshot?> LoadAsync(
        string providerKey,
        CancellationToken cancellationToken = default)
    {
        var path = GetPath(providerKey);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            return JsonConvert.DeserializeObject<SeriesCatalogSnapshot>(json);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to read series catalog at {Path} - treating as missing",
                path);
            return null;
        }
    }

    /// <summary>
    /// Atomically saves a lightweight series catalog.
    /// </summary>
    /// <param name="snapshot">Catalog to save.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task SaveAsync(
        SeriesCatalogSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var path = GetPath(snapshot.ProviderKey);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonConvert.SerializeObject(
            snapshot,
            Newtonsoft.Json.Formatting.Indented);

        var tempPath = path + ".tmp";
        await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, path, overwrite: true);
    }
}
