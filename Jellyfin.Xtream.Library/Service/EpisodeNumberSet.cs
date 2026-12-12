using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Jellyfin.Xtream.Library.Client.Models;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// The unique episode output files a provider listing can produce for a series.
/// </summary>
public static class EpisodeNumberSet
{
    private const string EncodingPrefix = "files-v1:";
    private static readonly JsonSerializerOptions SnapshotJsonOptions = new()
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>
    /// Encodes the distinct season/file identities the Series writer will produce.
    /// </summary>
    /// <param name="info">The provider's Series details.</param>
    /// <param name="seriesName">The sanitized name used by the writer.</param>
    /// <param name="customRemoveTerms">Provider title-removal terms.</param>
    /// <param name="regexRemovalPatterns">Provider filename-removal patterns.</param>
    /// <returns>The encoded identities, or null when episode details are unavailable.</returns>
    public static string? Encode(
        SeriesStreamInfo info,
        string seriesName,
        string? customRemoveTerms,
        string? regexRemovalPatterns)
    {
        if (info.Episodes == null)
        {
            return null;
        }

        var filesByPath = new Dictionary<string, EpisodeFile>(StrmSyncService.PathClaimComparer);
        foreach (var (seasonNumber, episodes) in info.Episodes)
        {
            foreach (var episode in episodes)
            {
                string fileName = StrmSyncService.BuildEpisodeFileName(
                    seriesName,
                    seasonNumber,
                    episode,
                    customRemoveTerms,
                    regexRemovalPatterns);
                string relativePath = Path.Combine($"Season {seasonNumber}", fileName);
                var file = new EpisodeFile { SeasonNumber = seasonNumber, FileName = fileName };
                if (!filesByPath.TryGetValue(relativePath, out var existing) ||
                    string.CompareOrdinal(fileName, existing.FileName) < 0)
                {
                    filesByPath[relativePath] = file;
                }
            }
        }

        var orderedFiles = filesByPath.Values
            .OrderBy(file => file.SeasonNumber)
            .ThenBy(file => file.FileName, StringComparer.Ordinal);
        return EncodingPrefix + JsonSerializer.Serialize(orderedFiles, SnapshotJsonOptions);
    }

    /// <summary>
    /// Counts distinct output files in an encoded episode set.
    /// </summary>
    /// <param name="encoded">The encoded episode set.</param>
    /// <returns>The number of output identities, or zero when it cannot be decoded.</returns>
    public static int Count(string? encoded)
        => TryDecode(encoded, out var files) ? files.Count : 0;

    /// <summary>
    /// Determines whether the encoded identity set is valid and agrees with its snapshot count.
    /// </summary>
    /// <param name="encoded">The encoded expected output identities.</param>
    /// <param name="expectedCount">The count stored with the identity set.</param>
    /// <returns>True when the format is supported and the unique identity count matches.</returns>
    public static bool IsValid(string? encoded, int expectedCount)
        => TryDecode(encoded, out var files) && files.Count == expectedCount;

    /// <summary>
    /// Checks whether every encoded output file exists in the Series folder.
    /// Null is the legacy snapshot representation and leaves the caller's file-count check
    /// authoritative. Malformed data is not trusted and requires the Series to be refreshed.
    /// </summary>
    /// <param name="seriesFolderPath">The Series folder.</param>
    /// <param name="encoded">The encoded expected output identities.</param>
    /// <param name="listing">Optional per-batch directory listing cache.</param>
    /// <returns>True when all expected files exist, or when the snapshot has no identity data.</returns>
    public static bool FolderHasEvery(
        string seriesFolderPath,
        string? encoded,
        ConcurrentDictionary<string, string[]>? listing = null)
        => FolderHasEveryCore(seriesFolderPath, encoded, expectedCount: null, listing);

    /// <summary>
    /// Checks whether every encoded output file exists and the snapshot count agrees with the set.
    /// </summary>
    /// <param name="seriesFolderPath">The Series folder.</param>
    /// <param name="encoded">The encoded expected output identities.</param>
    /// <param name="expectedCount">The episode count recorded beside the identities.</param>
    /// <param name="listing">Optional per-batch directory listing cache.</param>
    /// <returns>True when all expected files exist and the snapshot fields agree.</returns>
    public static bool FolderHasEvery(
        string seriesFolderPath,
        string? encoded,
        int expectedCount,
        ConcurrentDictionary<string, string[]>? listing = null)
        => FolderHasEveryCore(seriesFolderPath, encoded, expectedCount, listing);

    private static bool FolderHasEveryCore(
        string seriesFolderPath,
        string? encoded,
        int? expectedCount,
        ConcurrentDictionary<string, string[]>? listing)
    {
        if (encoded == null)
        {
            return true;
        }

        if (!TryDecode(encoded, out var expected))
        {
            return false;
        }

        if (expectedCount.HasValue && expected.Count != expectedCount.Value)
        {
            return false;
        }

        string[] existingFiles;
        try
        {
            existingFiles = listing != null
                ? listing.GetOrAdd(
                    seriesFolderPath,
                    StrmSyncService.GetSeriesStrmFiles)
                : StrmSyncService.GetSeriesStrmFiles(seriesFolderPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        var present = new HashSet<string>(StrmSyncService.PathClaimComparer);
        foreach (var file in existingFiles)
        {
            present.Add(Path.GetRelativePath(seriesFolderPath, file));
        }

        return expected.All(present.Contains);
    }

    private static bool TryDecode(string? encoded, out HashSet<string> files)
    {
        files = new HashSet<string>(StrmSyncService.PathClaimComparer);
        if (encoded == null || !encoded.StartsWith(EncodingPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            string payload = encoded[EncodingPrefix.Length..];
            var entries = JsonSerializer.Deserialize<List<EpisodeFile?>>(payload, SnapshotJsonOptions);
            if (entries == null)
            {
                return false;
            }

            foreach (var entry in entries)
            {
                if (entry == null ||
                    string.IsNullOrEmpty(entry.FileName) ||
                    entry.FileName.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                    entry.FileName.Contains(Path.AltDirectorySeparatorChar, StringComparison.Ordinal) ||
                    entry.FileName.Contains('/', StringComparison.Ordinal) ||
                    entry.FileName.Contains('\\', StringComparison.Ordinal) ||
                    !string.Equals(Path.GetFileName(entry.FileName), entry.FileName, StringComparison.Ordinal) ||
                    Encoding.UTF8.GetByteCount(entry.FileName) > StrmSyncService.MaxFileNameBytes ||
                    !string.Equals(Path.GetExtension(entry.FileName), ".strm", StringComparison.OrdinalIgnoreCase))
                {
                    files.Clear();
                    return false;
                }

                if (!files.Add(Path.Combine($"Season {entry.SeasonNumber}", entry.FileName)))
                {
                    files.Clear();
                    return false;
                }
            }

            string canonicalPayload = JsonSerializer.Serialize(
                entries
                    .Select(entry => entry!)
                    .OrderBy(entry => entry.SeasonNumber)
                    .ThenBy(entry => entry.FileName, StringComparer.Ordinal),
                SnapshotJsonOptions);
            return string.Equals(payload, canonicalPayload, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            files.Clear();
            return false;
        }
    }

    private sealed class EpisodeFile
    {
        public EpisodeFile()
        {
        }

        public required int SeasonNumber { get; init; }

        public required string FileName { get; init; }
    }
}
