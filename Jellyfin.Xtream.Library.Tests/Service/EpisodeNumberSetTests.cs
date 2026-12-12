using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public sealed class EpisodeNumberSetTests : IDisposable
{
    private readonly string _seriesFolderPath = Path.Combine(
        Path.GetTempPath(),
        "xtream-episode-set-" + Guid.NewGuid().ToString("N"));

    public EpisodeNumberSetTests()
    {
        Directory.CreateDirectory(_seriesFolderPath);
    }

    public void Dispose()
    {
        if (Directory.Exists(_seriesFolderPath))
        {
            Directory.Delete(_seriesFolderPath, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void Encode_CollapsesListingsThatProduceTheSameOutputFile()
    {
        var info = SeriesInfo(
            Episode(11, 1, "Pilot"),
            Episode(99, 1, "Pilot"),
            Episode(12, 1, "Alternate title"));

        string? encoded = EpisodeNumberSet.Encode(info, "Show", null, null);

        EpisodeNumberSet.Count(encoded).Should().Be(2);
        WriteEpisodeFile(1, "Show - S01E01 - Pilot.strm");
        EpisodeNumberSet.FolderHasEvery(_seriesFolderPath, encoded).Should().BeFalse(
            "a second listed output file with the same episode number is still expected");

        WriteEpisodeFile(1, "Show - S01E01 - Alternate title.strm");
        EpisodeNumberSet.FolderHasEvery(_seriesFolderPath, encoded).Should().BeTrue();
    }

    [Fact]
    public void Encode_IsDeterministicForEquivalentListingsInDifferentOrders()
    {
        var first = SeriesInfo(
            Episode(11, 1, "Zulu"),
            Episode(12, 1, "Alpha"),
            Episode(13, 1, "Pilot"));
        var reordered = SeriesInfo(
            Episode(13, 1, "Pilot"),
            Episode(12, 1, "Alpha"),
            Episode(11, 1, "Zulu"));

        EpisodeNumberSet.Encode(first, "Show", null, null)
            .Should().Be(EpisodeNumberSet.Encode(reordered, "Show", null, null));
    }

    [Fact]
    public void FolderHasEvery_DoesNotLetAStaleFileReplaceAMissingExpectedFile()
    {
        var info = SeriesInfo(
            Episode(11, 1, "Pilot"),
            Episode(13, 3, "Third"));
        string? encoded = EpisodeNumberSet.Encode(info, "Show", null, null);

        WriteEpisodeFile(1, "Show - S01E01 - Pilot.strm");
        WriteEpisodeFile(1, "Show - S01E02 - Stale.strm");

        EpisodeNumberSet.Count(encoded).Should().Be(2);
        EpisodeNumberSet.FolderHasEvery(_seriesFolderPath, encoded).Should().BeFalse();
    }

    [Fact]
    public void FolderHasEvery_RejectsAnInconsistentSnapshotCount()
    {
        string? encoded = EpisodeNumberSet.Encode(SeriesInfo(Episode(11, 1, "Pilot")), "Show", null, null);

        EpisodeNumberSet.FolderHasEvery(_seriesFolderPath, encoded, expectedCount: 2).Should().BeFalse();
    }

    [Fact]
    public void FolderHasEvery_LegacySnapshotWithoutIdentityDataLeavesCountFallbackAvailable()
    {
        EpisodeNumberSet.FolderHasEvery(Path.Combine(_seriesFolderPath, "not-created"), null)
            .Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-json")]
    [InlineData("files-v1:[{\"SeasonNumber\":1,\"FileName\":\"Show.strm\"}]")]
    [InlineData("files-v1:[{\"SeasonNumber\":2147483648,\"FileName\":\"Show.strm\"}]")]
    [InlineData("files-v1:[{\"SeasonNumber\":1,\"EpisodeNumber\":1,\"FileName\":\"../outside.strm\"}]")]
    public void FolderHasEvery_MalformedSnapshotDataRequiresRefresh(string encoded)
    {
        EpisodeNumberSet.FolderHasEvery(_seriesFolderPath, encoded).Should().BeFalse();
    }

    [Fact]
    public void FolderHasEvery_DuplicatePersistedPathsAreRejected()
    {
        const string encoded =
            "files-v1:[{\"SeasonNumber\":1,\"FileName\":\"Show - S01E01.strm\"},{\"SeasonNumber\":1,\"FileName\":\"Show - S01E01.strm\"}]";

        EpisodeNumberSet.IsValid(encoded, expectedCount: 1).Should().BeFalse();
    }

    [Fact]
    public void EncodeAndDecode_HandleIntegerBoundaryValuesWithoutRangeExpansion()
    {
        var info = new SeriesStreamInfo
        {
            Episodes = new Dictionary<int, ICollection<Episode>>
            {
                [int.MinValue] = new List<Episode> { Episode(11, int.MaxValue, "Boundary") },
            },
        };
        string? encoded = EpisodeNumberSet.Encode(info, "Show", null, null);
        string seasonFolder = Path.Combine(_seriesFolderPath, $"Season {int.MinValue}");
        Directory.CreateDirectory(seasonFolder);
        File.WriteAllText(
            Path.Combine(seasonFolder, $"Show - S{int.MinValue:D2}E{int.MaxValue:D2} - Boundary.strm"),
            "http://provider.test/series/u/p/11.mkv");

        EpisodeNumberSet.Count(encoded).Should().Be(1);
        EpisodeNumberSet.FolderHasEvery(_seriesFolderPath, encoded).Should().BeTrue();
    }

    private void WriteEpisodeFile(int season, string fileName)
    {
        string seasonFolder = Path.Combine(_seriesFolderPath, $"Season {season}");
        Directory.CreateDirectory(seasonFolder);
        File.WriteAllText(Path.Combine(seasonFolder, fileName), "http://provider.test/series/u/p/11.mkv");
    }

    private static SeriesStreamInfo SeriesInfo(params Episode[] episodes)
        => new()
        {
            Episodes = new Dictionary<int, ICollection<Episode>> { [1] = episodes.ToList() },
        };

    private static Episode Episode(int id, int number, string title)
        => new()
        {
            EpisodeId = id,
            EpisodeNum = number,
            Season = 1,
            Title = title,
            ContainerExtension = "mkv",
        };
}
