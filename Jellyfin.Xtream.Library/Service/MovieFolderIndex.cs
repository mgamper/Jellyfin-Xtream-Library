using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Indexes existing movie folders by the provider-owned stream files they contain.
/// </summary>
internal static class MovieFolderIndex
{
    internal static Dictionary<int, List<string>> Build(
        string basePath,
        StrmOwnerResolver owners,
        string providerBaseUrl,
        string providerUsername,
        bool providerRouteIsUnique)
    {
        var index = new Dictionary<int, List<string>>();
        if (!providerRouteIsUnique || !Directory.Exists(basePath) || IsReparsePoint(basePath))
        {
            return index;
        }

        string[] foldersOnDisk;
        try
        {
            foldersOnDisk = Directory.GetDirectories(basePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return index;
        }

        foreach (var folder in foldersOnDisk)
        {
            if (IsReparsePoint(folder))
            {
                continue;
            }

            string[] files;
            try
            {
                files = Directory.GetFiles(folder, "*.strm");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            string folderName = Path.GetFileName(folder);
            foreach (var file in files)
            {
                if (IsReparsePoint(file))
                {
                    continue;
                }

                string? url = StrmSyncService.ReadStrmUrl(file);
                int? streamId = owners.OwnerOf(url);
                if (streamId is not int id ||
                    id < 0 ||
                    !HasProviderRoute(url, providerBaseUrl, providerUsername))
                {
                    continue;
                }

                if (!index.TryGetValue(id, out var folders))
                {
                    folders = [];
                    index.Add(id, folders);
                }

                if (!folders.Contains(folderName, StringComparer.Ordinal))
                {
                    folders.Add(folderName);
                }
            }
        }

        return index;
    }

    internal static bool TryPick(
        IReadOnlyList<string> folders,
        string? recordedFolder,
        out string folder)
    {
        folder = string.Empty;
        if (folders.Count == 0)
        {
            return false;
        }

        if (folders.Count == 1)
        {
            folder = folders[0];
            return true;
        }

        var exact = folders.Where(candidate =>
            string.Equals(candidate, recordedFolder, StringComparison.Ordinal)).ToArray();
        if (exact.Length == 1)
        {
            folder = exact[0];
            return true;
        }

        var caseInsensitive = folders.Where(candidate =>
            string.Equals(candidate, recordedFolder, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (caseInsensitive.Length == 1)
        {
            folder = caseInsensitive[0];
            return true;
        }

        return false;
    }

    internal static bool HasProviderRoute(string? url, string providerBaseUrl, string providerUsername)
    {
        if (string.IsNullOrEmpty(url))
        {
            return false;
        }

        string normalizedBaseUrl = providerBaseUrl.TrimEnd('/');
        string[] prefixes =
        [
            normalizedBaseUrl + "/movie/",
            providerBaseUrl + "/movie/",
        ];

        foreach (string prefix in prefixes.Distinct(StringComparer.Ordinal))
        {
            if (!url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int accountEnd = url.IndexOf('/', prefix.Length);
            if (accountEnd < 0)
            {
                return false;
            }

            return url.AsSpan(prefix.Length, accountEnd - prefix.Length)
                .Equals(providerUsername, StringComparison.Ordinal);
        }

        return false;
    }

    internal static bool ContainsReparsePoint(string rootPath, string path)
    {
        string fullRoot = Path.GetFullPath(rootPath);
        string fullPath = Path.GetFullPath(path);
        string relativePath = Path.GetRelativePath(fullRoot, fullPath);
        if (Path.IsPathRooted(relativePath) ||
            relativePath == ".." ||
            relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
            relativePath.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal))
        {
            return true;
        }

        string currentPath = fullRoot;
        if (IsReparsePoint(currentPath))
        {
            return true;
        }

        if (relativePath == ".")
        {
            return false;
        }

        foreach (string segment in relativePath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries))
        {
            currentPath = Path.Combine(currentPath, segment);
            if (IsReparsePoint(currentPath))
            {
                return true;
            }

            if (!File.Exists(currentPath) && !Directory.Exists(currentPath))
            {
                break;
            }
        }

        return false;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
