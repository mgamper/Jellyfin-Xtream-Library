using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using Jellyfin.Xtream.Library.Service;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public sealed class MovieFolderIndexTests : IDisposable
{
    private readonly string _rootPath = Path.Combine(
        Path.GetTempPath(),
        "xtream-movie-folder-index-" + Guid.NewGuid().ToString("N"));

    public MovieFolderIndexTests()
    {
        Directory.CreateDirectory(_rootPath);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootPath))
        {
            Directory.Delete(_rootPath, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void Build_IndexesOnlyStreamsOnTheExactProviderRouteAndAccount()
    {
        WriteStrm("Owned", "http://provider0.test/movie/user/pass/10.mp4");
        WriteStrm("Other host", "http://provider1.test/movie/user/pass/20.mp4");
        WriteStrm("Other account", "http://provider0.test/movie/other/pass/30.mp4");
        WriteStrm("Old endpoint", "http://old-provider.test/movie/user/pass/40.mp4");
        WriteStrm("Dispatcharr", "http://dispatcharr.test/proxy/vod/movie/id?stream_id=50");

        var index = MovieFolderIndex.Build(
            _rootPath,
            new StrmOwnerResolver("http://provider0.test", ScopeToProvider: false, Username: "user"),
            "http://provider0.test",
            "user",
            providerRouteIsUnique: true);

        index.Keys.Should().Equal(10);
        index[10].Should().Equal("Owned");
    }

    [Fact]
    public void Build_DoesNotAssignOwnershipWhenTheProviderRouteIsAmbiguous()
    {
        WriteStrm("Owned", "http://provider0.test/movie/user/pass/10.mp4");

        var index = MovieFolderIndex.Build(
            _rootPath,
            new StrmOwnerResolver("http://provider0.test", ScopeToProvider: true, Username: "user"),
            "http://provider0.test",
            "user",
            providerRouteIsUnique: false);

        index.Should().BeEmpty();
    }

    [Fact]
    public void TryPick_RequiresRecordedPlacementWhenStreamAppearsInMultipleFolders()
    {
        string[] folders = ["Alpha [tmdbid-1]", "Beta [tmdbid-1]"];

        MovieFolderIndex.TryPick(folders, "Beta [tmdbid-1]", out string picked).Should().BeTrue();
        picked.Should().Be("Beta [tmdbid-1]");
        MovieFolderIndex.TryPick(folders, "Missing [tmdbid-1]", out _).Should().BeFalse();
    }

    [Fact]
    public void Build_AndPathValidation_DoNotFollowReparsePoints()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string outsidePath = _rootPath + "-outside";
        string targetFolder = Path.Combine(outsidePath, "Movie");
        Directory.CreateDirectory(targetFolder);
        File.WriteAllText(
            Path.Combine(targetFolder, "Movie.strm"),
            "http://provider0.test/movie/user/pass/10.mp4");
        string linkPath = Path.Combine(_rootPath, "Movie");
        Directory.CreateSymbolicLink(linkPath, targetFolder);
        try
        {
            var index = MovieFolderIndex.Build(
                _rootPath,
                new StrmOwnerResolver("http://provider0.test", ScopeToProvider: true, Username: "user"),
                "http://provider0.test",
                "user",
                providerRouteIsUnique: true);

            index.Should().BeEmpty();
            MovieFolderIndex.ContainsReparsePoint(_rootPath, Path.Combine(linkPath, "Movie.strm"))
                .Should().BeTrue();
        }
        finally
        {
            Directory.Delete(outsidePath, recursive: true);
        }
    }

    private void WriteStrm(string folderName, string url)
    {
        string folderPath = Path.Combine(_rootPath, folderName);
        Directory.CreateDirectory(folderPath);
        File.WriteAllText(Path.Combine(folderPath, folderName + ".strm"), url);
    }
}
