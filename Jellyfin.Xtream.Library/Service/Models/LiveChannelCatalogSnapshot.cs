// Copyright (C) 2024  Roland Breitschaft

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.

// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Xtream.Library.Client.Models;

namespace Jellyfin.Xtream.Library.Service.Models;

/// <summary>
/// Provider-wide raw Live TV listing, independent of user selection and output scope.
/// </summary>
public sealed class LiveChannelCatalogSnapshot
{
    /// <summary>
    /// The current serialized catalog format.
    /// </summary>
    public const int CurrentVersion = 1;

    /// <summary>
    /// Gets or sets the catalog format version.
    /// </summary>
    public int Version { get; set; } = CurrentVersion;

    /// <summary>
    /// Gets or sets the stable, non-secret provider identity hash.
    /// </summary>
    public string ProviderKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets when the provider listing was fetched.
    /// </summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// Gets or sets categories indexed by category id.
    /// </summary>
    public Dictionary<int, LiveChannelCatalogCategory> Categories { get; set; } = new();

    /// <summary>
    /// Gets or sets every provider channel indexed by stream id.
    /// </summary>
    public Dictionary<int, LiveChannelCatalogEntry> Channels { get; set; } = new();

    /// <summary>
    /// Creates a raw catalog from the provider's lightweight category and channel listings.
    /// Duplicate stream ids use the first listing entry, matching the existing Live TV fetch path.
    /// </summary>
    /// <param name="providerKey">The stable provider identity hash.</param>
    /// <param name="categories">Provider categories.</param>
    /// <param name="channels">Provider-wide channel listing.</param>
    /// <param name="providerUsername">The provider username to exclude from URL values before persistence.</param>
    /// <param name="providerPassword">The provider password to exclude from URL values before persistence.</param>
    /// <returns>The raw catalog.</returns>
    public static LiveChannelCatalogSnapshot FromListings(
        string providerKey,
        IEnumerable<Category> categories,
        IEnumerable<LiveStreamInfo> channels,
        string providerUsername,
        string providerPassword)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        ArgumentNullException.ThrowIfNull(categories);
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(providerUsername);
        ArgumentNullException.ThrowIfNull(providerPassword);

        var snapshot = new LiveChannelCatalogSnapshot
        {
            ProviderKey = providerKey,
            CreatedAt = DateTime.UtcNow,
        };

        foreach (var category in categories)
        {
            snapshot.Categories[category.CategoryId] = new LiveChannelCatalogCategory
            {
                CategoryId = category.CategoryId,
                CategoryName = category.CategoryName ?? string.Empty,
                ParentId = category.ParentId == 0 ? null : category.ParentId,
            };
        }

        foreach (var channel in channels)
        {
            if (snapshot.Channels.ContainsKey(channel.StreamId))
            {
                continue;
            }

            snapshot.Channels[channel.StreamId] = new LiveChannelCatalogEntry
            {
                StreamId = channel.StreamId,
                Name = channel.Name ?? string.Empty,
                Num = channel.Num,
                StreamType = channel.StreamType ?? string.Empty,
                StreamIcon = SanitizeListingUrl(channel.StreamIcon, providerUsername, providerPassword),
                EpgChannelId = channel.EpgChannelId ?? string.Empty,
                Added = channel.Added ?? string.Empty,
                CategoryId = channel.CategoryId,
                CategoryIds = channel.CategoryIds?.Distinct().ToArray(),
                CustomSid = channel.CustomSid ?? string.Empty,
                TvArchive = channel.TvArchive,
                TvArchiveDuration = channel.TvArchiveDuration,
                DirectSource = SanitizeListingUrl(channel.DirectSource, providerUsername, providerPassword),
                IsAdult = channel.IsAdult,
                StreamStats = CopyStreamStats(channel.StreamStats),
            };
        }

        return snapshot;
    }

    internal static string CreateCredentialFingerprint(string providerKey, string password)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(providerKey, ":", password)))).ToLowerInvariant();

    internal static StreamStatsInfo? CopyStreamStats(StreamStatsInfo? stats)
        => stats is null
            ? null
            : new StreamStatsInfo
            {
                Resolution = stats.Resolution,
                VideoCodec = stats.VideoCodec,
                AudioCodec = stats.AudioCodec,
                SourceFps = stats.SourceFps,
                AudioChannelsRaw = stats.AudioChannelsRaw?.DeepClone(),
                AudioSampleRateRaw = stats.AudioSampleRateRaw?.DeepClone(),
                AudioBitrateRaw = stats.AudioBitrateRaw?.DeepClone(),
                VideoProfileRaw = stats.VideoProfileRaw?.DeepClone(),
                VideoLevelRaw = stats.VideoLevelRaw?.DeepClone(),
                Bitrate = stats.Bitrate,
            };

    private static string SanitizeListingUrl(string? value, string username, string password)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var decoded = Uri.UnescapeDataString(value);
        if (ContainsCredential(decoded, username)
            || ContainsCredential(decoded, password)
            || (Uri.TryCreate(value, UriKind.Absolute, out var uri)
                && (!string.IsNullOrEmpty(uri.UserInfo) || HasCredentialQuery(uri.Query))))
        {
            return string.Empty;
        }

        return value;
    }

    private static bool ContainsCredential(string value, string credential)
        => !string.IsNullOrEmpty(credential)
            && value.Contains(credential, StringComparison.OrdinalIgnoreCase);

    private static bool HasCredentialQuery(string query)
    {
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var key = Uri.UnescapeDataString(pair.Split('=', 2)[0])
                .Where(char.IsLetterOrDigit)
                .ToArray();
            var normalizedKey = new string(key).ToLowerInvariant();
            if (normalizedKey is
                "user" or "username" or "userid"
                or "pass" or "password" or "passwd" or "pwd"
                or "token" or "accesstoken" or "refreshtoken" or "authtoken"
                or "auth" or "authorization"
                or "key" or "apikey" or "accesskey" or "secretkey"
                or "secret" or "clientsecret")
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Provider category metadata for a raw Live TV catalog.
/// </summary>
public sealed class LiveChannelCatalogCategory
{
    /// <summary>
    /// Gets or sets the provider category id.
    /// </summary>
    public int CategoryId { get; set; }

    /// <summary>
    /// Gets or sets the provider category name.
    /// </summary>
    public string CategoryName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the parent category id, when supplied by the provider.
    /// </summary>
    public int? ParentId { get; set; }
}

/// <summary>
/// Raw provider listing data for one Live TV channel. It contains no runtime or output-scope state.
/// </summary>
public sealed class LiveChannelCatalogEntry
{
    /// <summary>
    /// Gets or sets the provider stream id.
    /// </summary>
    public int StreamId { get; set; }

    /// <summary>
    /// Gets or sets the provider channel name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the provider channel number.
    /// </summary>
    public int Num { get; set; }

    /// <summary>
    /// Gets or sets the provider stream type.
    /// </summary>
    public string StreamType { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the provider channel icon.
    /// </summary>
    public string StreamIcon { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the provider EPG channel id.
    /// </summary>
    public string EpgChannelId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the provider's raw added value.
    /// </summary>
    public string Added { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the primary category id.
    /// </summary>
    public int? CategoryId { get; set; }

    /// <summary>
    /// Gets or sets the complete provider category membership.
    /// </summary>
    public int[]? CategoryIds { get; set; }

    /// <summary>
    /// Gets or sets the provider custom SID.
    /// </summary>
    public string CustomSid { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the provider offers archive playback.
    /// </summary>
    public bool TvArchive { get; set; }

    /// <summary>
    /// Gets or sets the provider archive duration in days.
    /// </summary>
    public int TvArchiveDuration { get; set; }

    /// <summary>
    /// Gets or sets a safe direct source value from the listing.
    /// Credential-bearing values are omitted.
    /// </summary>
    public string DirectSource { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the provider marks the channel as adult.
    /// </summary>
    public bool IsAdult { get; set; }

    /// <summary>
    /// Gets or sets stream statistics included in the provider listing.
    /// </summary>
    public StreamStatsInfo? StreamStats { get; set; }

    /// <summary>
    /// Projects this raw listing entry into the existing output channel model.
    /// </summary>
    /// <returns>A new channel projection.</returns>
    public LiveStreamInfo ToLiveStreamInfo()
        => new()
        {
            StreamId = StreamId,
            Name = Name,
            Num = Num,
            StreamType = StreamType,
            StreamIcon = StreamIcon,
            EpgChannelId = EpgChannelId,
            Added = Added,
            CategoryId = CategoryId,
            CategoryIds = CategoryIds?.ToArray(),
            CustomSid = CustomSid,
            TvArchive = TvArchive,
            TvArchiveDuration = TvArchiveDuration,
            DirectSource = DirectSource,
            IsAdult = IsAdult,
            StreamStats = LiveChannelCatalogSnapshot.CopyStreamStats(StreamStats),
        };
}
