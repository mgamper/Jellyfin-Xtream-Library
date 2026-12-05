using System;
using System.Collections.Generic;

namespace Jellyfin.Xtream.Library.Service.Models;

/// <summary>
/// Lightweight snapshot of the complete series listing from one provider.
/// Contains listing data only and requires no per-series detail requests.
/// </summary>
public class SeriesCatalogSnapshot
{
    /// <summary>
    /// Gets or sets the snapshot format version.
    /// </summary>
    public int Version { get; set; } = 1;

    /// <summary>
    /// Gets or sets when the catalog was created.
    /// </summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// Gets or sets the provider-specific key.
    /// </summary>
    public string ProviderKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the provider category names indexed by category id.
    /// </summary>
    public Dictionary<int, string> Categories { get; set; } = new();

    /// <summary>
    /// Gets or sets all series indexed by series id.
    /// </summary>
    public Dictionary<int, SeriesCatalogEntry> Series { get; set; } = new();
}

/// <summary>
/// Lightweight provider listing entry for one series.
/// </summary>
public class SeriesCatalogEntry
{
    /// <summary>
    /// Gets or sets the Xtream series id.
    /// </summary>
    public int SeriesId { get; set; }

    /// <summary>
    /// Gets or sets the provider title.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the provider cover URL.
    /// </summary>
    public string Cover { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets every provider category containing this series.
    /// </summary>
    public HashSet<int> CategoryIds { get; set; } = new();
}
