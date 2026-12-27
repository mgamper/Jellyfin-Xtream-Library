using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Service.Models;

namespace Jellyfin.Xtream.Library.Service;

internal static class DispatcharrMovieProvenanceVerifier
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    internal static DispatcharrMovieProvenance? Capture(
        ProviderConfig provider,
        IReadOnlyList<ProviderConfig> providers,
        int movieId,
        string moviesRoot,
        Candidate candidate)
    {
        if (!IsUnambiguous(provider, providers, candidate.IsFallback)
            || (!candidate.IsFallback && !Guid.TryParse(candidate.Uuid, out _))
            || candidate.StreamIds.Count == 0
            || candidate.StreamIds.Distinct().Count() != candidate.StreamIds.Count
            || candidate.Folders.Count == 0
            || candidate.Folders.Distinct(PathComparer).Count() != candidate.Folders.Count)
        {
            return null;
        }

        var proof = new DispatcharrMovieProvenance
        {
            ProviderId = provider.ProviderId,
            MovieId = movieId,
            MovieUuid = candidate.Uuid,
            IsXtreamFallback = candidate.IsFallback,
            ExpectedStreamIds = candidate.StreamIds.ToList(),
        };
        try
        {
            foreach (string folder in candidate.Folders)
            {
                if (!Directory.Exists(folder) || MovieFolderIndex.ContainsReparsePoint(moviesRoot, folder))
                {
                    return null;
                }

                string[] files = Directory.GetFiles(folder, "*.strm");
                foreach (int streamId in candidate.StreamIds)
                {
                    var matching = files.Where(path =>
                        !MovieFolderIndex.ContainsReparsePoint(moviesRoot, path)
                        && Matches(provider, movieId, candidate.Uuid, candidate.IsFallback, streamId, path)).ToArray();
                    if (matching.Length != 1)
                    {
                        return null;
                    }

                    proof.Outputs.Add(new DispatcharrMovieOutput
                    {
                        RelativePath = Path.GetRelativePath(moviesRoot, matching[0]),
                        StreamId = streamId,
                    });
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        return proof;
    }

    internal static bool Verify(
        ProviderConfig provider,
        IReadOnlyList<ProviderConfig> providers,
        int movieId,
        string moviesRoot,
        IReadOnlyCollection<string> expectedFolders,
        DispatcharrMovieProvenance? proof,
        out List<string> verifiedPaths)
    {
        verifiedPaths = [];
        if (proof is null || proof.Version != 1 || proof.MovieId != movieId
            || !Guid.TryParse(proof.ProviderId, out var proofProvider)
            || !Guid.TryParse(provider.ProviderId, out var currentProvider)
            || proofProvider != currentProvider
            || !IsUnambiguous(provider, providers, proof.IsXtreamFallback)
            || (!proof.IsXtreamFallback && !Guid.TryParse(proof.MovieUuid, out _))
            || proof.Outputs is null || proof.Outputs.Count == 0 || expectedFolders.Count == 0
            || proof.ExpectedStreamIds is null || proof.ExpectedStreamIds.Count == 0
            || proof.ExpectedStreamIds.Distinct().Count() != proof.ExpectedStreamIds.Count)
        {
            return false;
        }

        try
        {
            var folders = expectedFolders.Select(Path.GetFullPath).ToHashSet(PathComparer);
            var byFolder = new Dictionary<string, HashSet<int>>(PathComparer);
            var paths = new HashSet<string>(PathComparer);
            foreach (var output in proof.Outputs)
            {
                if (output is null || string.IsNullOrWhiteSpace(output.RelativePath)
                    || Path.IsPathRooted(output.RelativePath))
                {
                    return false;
                }

                string path = Path.GetFullPath(Path.Combine(moviesRoot, output.RelativePath));
                string? folder = Path.GetDirectoryName(path);
                if (folder is null || !folders.Contains(folder) || !paths.Add(path)
                    || !string.Equals(Path.GetExtension(path), ".strm", StringComparison.OrdinalIgnoreCase)
                    || MovieFolderIndex.ContainsReparsePoint(moviesRoot, path)
                    || !File.Exists(path)
                    || !Matches(provider, movieId, proof.MovieUuid, proof.IsXtreamFallback, output.StreamId, path))
                {
                    return false;
                }

                if (!byFolder.TryGetValue(folder, out var ids))
                {
                    ids = [];
                    byFolder.Add(folder, ids);
                }

                if (!ids.Add(output.StreamId))
                {
                    return false;
                }

                verifiedPaths.Add(path);
            }

            return byFolder.Count == folders.Count
                && byFolder.Values.All(ids => ids.SetEquals(proof.ExpectedStreamIds));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            verifiedPaths.Clear();
            return false;
        }
    }

    private static bool IsUnambiguous(ProviderConfig provider, IReadOnlyList<ProviderConfig> providers, bool fallback)
    {
        if (!Guid.TryParse(provider.ProviderId, out var id)
            || providers.Count(p => Guid.TryParse(p.ProviderId, out var other) && other == id) != 1)
        {
            return false;
        }

        string configuredRoute = fallback ? provider.BaseUrl : provider.EffectiveDispatcharrBaseUrl;
        if (!TryRoute(configuredRoute, out _))
        {
            return false;
        }

        List<ProviderConfig> sharing;
        try
        {
            string root = Path.GetFullPath(Path.Combine(provider.LibraryPath, "Movies"));
            sharing = providers.Where(p =>
            {
                string other = Path.GetFullPath(Path.Combine(p.LibraryPath, "Movies"));
                return Overlaps(root, other);
            }).ToList();
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return false;
        }

        if (fallback)
        {
            var connection = new ConnectionInfo(provider.BaseUrl, provider.Username, provider.Password);
            return sharing.Count(p =>
            {
                var other = new ConnectionInfo(p.BaseUrl, p.Username, p.Password);
                return SameRoute(connection.BaseUrl, other.BaseUrl)
                    && string.Equals(connection.UserName, other.UserName, StringComparison.Ordinal);
            }) == 1;
        }

        return sharing.Count(p =>
            SameRoute(p.EffectiveDispatcharrBaseUrl, provider.EffectiveDispatcharrBaseUrl)) == 1;
    }

    private static bool SameRoute(string first, string second)
        => TryRoute(first, out var firstUri)
            && TryRoute(second, out var secondUri)
            && string.Equals(firstUri.Scheme, secondUri.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(firstUri.IdnHost, secondUri.IdnHost, StringComparison.OrdinalIgnoreCase)
            && firstUri.Port == secondUri.Port
            && string.Equals(firstUri.AbsolutePath.TrimEnd('/'), secondUri.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private static bool TryRoute(string value, [NotNullWhen(true)] out Uri? uri)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps)
            && string.IsNullOrEmpty(parsed.Query)
            && string.IsNullOrEmpty(parsed.Fragment))
        {
            uri = parsed;
            return true;
        }

        uri = null;
        return false;
    }

    private static bool Overlaps(string first, string second)
    {
        string firstPrefix = Path.TrimEndingDirectorySeparator(first) + Path.DirectorySeparatorChar;
        string secondPrefix = Path.TrimEndingDirectorySeparator(second) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return PathComparer.Equals(first, second)
            || firstPrefix.StartsWith(secondPrefix, comparison)
            || secondPrefix.StartsWith(firstPrefix, comparison);
    }

    private static bool Matches(ProviderConfig provider, int movieId, string? uuid, bool fallback, int streamId, string path)
    {
        string? actual = StrmSyncService.ReadStrmUrl(path);
        if (!fallback)
        {
            string expected = $"{provider.EffectiveDispatcharrBaseUrl}/proxy/vod/movie/{uuid}?stream_id={streamId}";
            return string.Equals(actual, expected, StringComparison.Ordinal);
        }

        var connection = new ConnectionInfo(provider.BaseUrl, provider.Username, provider.Password);
        var owners = new StrmOwnerResolver(connection.BaseUrl, false, null, connection.UserName);
        return streamId == movieId
            && actual?.StartsWith(
                $"{connection.BaseUrl}/movie/{connection.UserName}/{connection.Password}/{movieId}.",
                StringComparison.Ordinal) == true
            && MovieFolderIndex.HasProviderRoute(actual, connection.BaseUrl, connection.UserName)
            && owners.OwnerOf(actual) == movieId;
    }

    internal sealed record Candidate(string? Uuid, bool IsFallback, IReadOnlyList<int> StreamIds, IReadOnlyList<string> Folders);
}
