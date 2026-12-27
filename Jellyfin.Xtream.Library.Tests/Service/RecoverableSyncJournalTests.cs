// Copyright (C) 2024  Roland Breitschaft

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Jellyfin.Xtream.Library.Service;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public sealed class RecoverableSyncJournalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "xtream-recovery-" + Guid.NewGuid().ToString("N"));

    public RecoverableSyncJournalTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task ReplacementRollbackRestoresPreviousFileAndTimestamp()
    {
        string movies = Path.Combine(_root, "Movies");
        string path = Path.Combine(movies, "Movie.strm");
        Directory.CreateDirectory(movies);
        await File.WriteAllTextAsync(path, "old");
        var stamp = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, stamp);

        var journal = await StartJournal(movies, strm => strm.Contains("Movie", StringComparison.Ordinal));
        await journal.ReplaceTextAsync(path, "new", CancellationToken.None);
        await journal.RollbackAsync(CancellationToken.None);

        (await File.ReadAllTextAsync(path)).Should().Be("old");
        File.GetLastWriteTimeUtc(path).Should().Be(stamp);
    }

    [Fact]
    public async Task PartialReplacementFailureLeavesPreviousFile()
    {
        string movies = Path.Combine(_root, "Movies");
        string path = Path.Combine(movies, "Movie.strm");
        Directory.CreateDirectory(movies);
        await File.WriteAllTextAsync(path, "old");
        var journal = await StartJournal(movies, _ => true);

        Func<Task> replace = () => journal.ReplaceTextAsync(path, "new", new CancellationToken(true));
        await replace.Should().ThrowAsync<OperationCanceledException>();

        await journal.RollbackAsync(CancellationToken.None);
        (await File.ReadAllTextAsync(path)).Should().Be("old");
    }

    [Fact]
    public async Task DeleteAndMoveRollBackRecoverably()
    {
        string movies = Path.Combine(_root, "Movies");
        string deleted = Path.Combine(movies, "Delete.strm");
        string from = Path.Combine(movies, "From.strm");
        string to = Path.Combine(movies, "To.strm");
        Directory.CreateDirectory(movies);
        await File.WriteAllTextAsync(deleted, "deleted");
        await File.WriteAllTextAsync(from, "from");
        await File.WriteAllTextAsync(to, "to");
        var journal = await StartJournal(movies, _ => true);

        journal.Delete(deleted);
        journal.Move(from, to).Should().BeTrue();
        await journal.RollbackAsync(CancellationToken.None);

        (await File.ReadAllTextAsync(deleted)).Should().Be("deleted");
        (await File.ReadAllTextAsync(from)).Should().Be("from");
        (await File.ReadAllTextAsync(to)).Should().Be("to");
    }

    [Fact]
    public async Task RepeatedRecoveryIsIdempotent()
    {
        string movies = Path.Combine(_root, "Movies");
        string path = Path.Combine(movies, "Movie.strm");
        Directory.CreateDirectory(movies);
        await File.WriteAllTextAsync(path, "old");
        var journal = await StartJournal(movies, _ => true);
        await journal.ReplaceTextAsync(path, "new", CancellationToken.None);
        await journal.RollbackAsync(CancellationToken.None);

        await RecoverableSyncJournal.RecoverIncompleteAsync(_root, NullLogger.Instance, CancellationToken.None);
        await RecoverableSyncJournal.RecoverIncompleteAsync(_root, NullLogger.Instance, CancellationToken.None);

        (await File.ReadAllTextAsync(path)).Should().Be("old");
    }

    [Fact]
    public async Task CommittedJournalDoesNotRunStartupRecovery()
    {
        string movies = Path.Combine(_root, "Movies");
        string path = Path.Combine(movies, "Movie.strm");
        Directory.CreateDirectory(movies);
        await File.WriteAllTextAsync(path, "old");
        var journal = await StartJournal(movies, _ => true);
        await journal.ReplaceTextAsync(path, "new", CancellationToken.None);
        await journal.CommitAsync(CancellationToken.None);

        await RecoverableSyncJournal.RecoverIncompleteAsync(_root, NullLogger.Instance, CancellationToken.None);

        (await File.ReadAllTextAsync(path)).Should().Be("new");
    }

    [Fact]
    public async Task SharedFolderProviderIsolationPreservesForeignFile()
    {
        string movies = Path.Combine(_root, "Movies");
        string own = Path.Combine(movies, "Own.strm");
        string foreign = Path.Combine(movies, "Foreign.strm");
        Directory.CreateDirectory(movies);
        await File.WriteAllTextAsync(own, "http://provider-a.test/movie/u/p/1.mp4");
        await File.WriteAllTextAsync(foreign, "http://provider-b.test/movie/u/p/2.mp4");
        var journal = await StartJournal(movies, path =>
            path.EndsWith("Own.strm", StringComparison.Ordinal)
            && File.ReadAllText(path).Contains("provider-a.test", StringComparison.Ordinal));

        await journal.ReplaceTextAsync(own, "http://provider-a.test/movie/u/p/3.mp4", CancellationToken.None);
        await File.WriteAllTextAsync(foreign, "http://provider-b.test/movie/u/p/200.mp4");
        await journal.RollbackAsync(CancellationToken.None);

        (await File.ReadAllTextAsync(own)).Should().StartWith("http://provider-a.test");
        (await File.ReadAllTextAsync(foreign)).Should().Be("http://provider-b.test/movie/u/p/200.mp4");
    }

    [Fact]
    public async Task NewProviderFileIsRemovedByRollback()
    {
        string movies = Path.Combine(_root, "Movies");
        Directory.CreateDirectory(movies);
        string path = Path.Combine(movies, "New.strm");
        var journal = await StartJournal(movies, _ => true);

        await journal.ReplaceTextAsync(path, "new", CancellationToken.None);
        await journal.RollbackAsync(CancellationToken.None);

        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public async Task MissingDeleteBackupRequiresManualRecovery()
    {
        string movies = Path.Combine(_root, "Movies");
        string path = Path.Combine(movies, "Delete.strm");
        Directory.CreateDirectory(movies);
        await File.WriteAllTextAsync(path, "old");
        var journal = await StartJournal(movies, _ => true);
        journal.Delete(path);

        string transactionDirectory = Path.Combine(_root, "xtream-library", ".transactions");
        foreach (string backup in Directory.EnumerateFiles(transactionDirectory, "*", SearchOption.AllDirectories))
        {
            if (backup.Contains(".backups", StringComparison.Ordinal))
            {
                File.Delete(backup);
            }
        }

        await journal.RollbackAsync(CancellationToken.None);
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public async Task CorruptDeleteBackupRequiresManualRecoveryAndPreservesExternalFile()
    {
        string movies = Path.Combine(_root, "Movies");
        string path = Path.Combine(movies, "Delete.strm");
        Directory.CreateDirectory(movies);
        await File.WriteAllTextAsync(path, "old");
        var journal = await StartJournal(movies, _ => true);
        journal.Delete(path);

        string transactionDirectory = Path.Combine(_root, "xtream-library", ".transactions");
        foreach (string backup in Directory.EnumerateFiles(transactionDirectory, "*", SearchOption.AllDirectories))
        {
            if (backup.Contains(".backups", StringComparison.Ordinal))
            {
                await File.WriteAllTextAsync(backup, "corrupt");
            }
        }

        await journal.RollbackAsync(CancellationToken.None);
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public async Task ExternalReplacementModificationIsPreservedForManualRecovery()
    {
        string movies = Path.Combine(_root, "Movies");
        string path = Path.Combine(movies, "Movie.strm");
        Directory.CreateDirectory(movies);
        await File.WriteAllTextAsync(path, "old");
        var journal = await StartJournal(movies, _ => true);
        await journal.ReplaceTextAsync(path, "transaction", CancellationToken.None);
        await File.WriteAllTextAsync(path, "external modification");

        await journal.RollbackAsync(CancellationToken.None);

        (await File.ReadAllTextAsync(path)).Should().Be("external modification");
    }

    [Fact]
    public async Task MissingDestinationIsRestoredFromVerifiedBackup()
    {
        string movies = Path.Combine(_root, "Movies");
        string path = Path.Combine(movies, "Movie.strm");
        Directory.CreateDirectory(movies);
        await File.WriteAllTextAsync(path, "old");
        var journal = await StartJournal(movies, _ => true);
        await journal.ReplaceTextAsync(path, "transaction", CancellationToken.None);
        File.Delete(path);

        await journal.RollbackAsync(CancellationToken.None);

        (await File.ReadAllTextAsync(path)).Should().Be("old");
    }

    [Fact]
    public async Task ProviderOwnedSidecarDeletionRestoresOnRollback()
    {
        string movies = Path.Combine(_root, "Movies");
        string strm = Path.Combine(movies, "Movie.strm");
        string nfo = Path.Combine(movies, "Movie.nfo");
        Directory.CreateDirectory(movies);
        await File.WriteAllTextAsync(strm, "http://provider.test/movie/u/p/1.mp4");
        await File.WriteAllTextAsync(nfo, "old nfo");
        var journal = await StartJournal(movies, _ => _.Contains("provider.test", StringComparison.Ordinal));

        journal.Delete(nfo);
        await journal.RollbackAsync(CancellationToken.None);

        (await File.ReadAllTextAsync(nfo)).Should().Be("old nfo");
    }

    [Fact]
    public async Task SnapshotDirectoryRollbackPreservesUnknownNewSnapshotAndRestoresOldSnapshot()
    {
        string movies = Path.Combine(_root, "Movies");
        string snapshotDirectory = Path.Combine(_root, "xtream-library", ".snapshots", "provider-test");
        Directory.CreateDirectory(movies);
        Directory.CreateDirectory(snapshotDirectory);
        string oldSnapshot = Path.Combine(snapshotDirectory, "snapshot_old.json");
        await File.WriteAllTextAsync(oldSnapshot, "old snapshot");
        var journal = await StartJournal(movies, _ => false);
        journal.CaptureExistingDirectory(snapshotDirectory, "snapshot_*.json");
        await File.WriteAllTextAsync(Path.Combine(snapshotDirectory, "snapshot_new.json"), "new snapshot");

        await journal.RollbackAsync(CancellationToken.None);

        (await File.ReadAllTextAsync(oldSnapshot)).Should().Be("old snapshot");
        File.Exists(Path.Combine(snapshotDirectory, "snapshot_new.json")).Should().BeTrue(
            "an unknown snapshot was not proven to belong to the interrupted transaction");
    }

    [Fact]
    public async Task PartialJournalStartupRecoveryPreservesCompletedCategoryAndRollsBackFailedCategory()
    {
        string movies = Path.Combine(_root, "Movies");
        string completed = Path.Combine(movies, "Completed.strm");
        string failed = Path.Combine(movies, "Failed.strm");
        Directory.CreateDirectory(movies);
        await File.WriteAllTextAsync(completed, "completed-before");
        await File.WriteAllTextAsync(failed, "failed-before");
        var journal = await StartJournal(movies, _ => true);

        await journal.ReplaceTextAsync(completed, "completed-after", CancellationToken.None, "movie:1");
        journal.MarkCategoryCompleted("movie:1");
        await journal.ReplaceTextAsync(failed, "failed-after", CancellationToken.None, "movie:2");
        journal.MarkCategoryFailed("movie:2");
        await journal.LeavePartialAsync(CancellationToken.None);

        await RecoverableSyncJournal.RecoverIncompleteAsync(_root, NullLogger.Instance, CancellationToken.None);

        (await File.ReadAllTextAsync(completed)).Should().Be("completed-after");
        (await File.ReadAllTextAsync(failed)).Should().Be("failed-before");
    }

    [Fact]
    public async Task CrashBeforeAppliedRecordWithBeforeHashIsNoMutation()
    {
        string movies = Path.Combine(_root, "Movies");
        string path = Path.Combine(movies, "Movie.strm");
        Directory.CreateDirectory(movies);
        await File.WriteAllTextAsync(path, "old");
        var journal = await StartJournal(movies, _ => true);

        await journal.ReplaceTextAsync(path, "transaction", CancellationToken.None);
        await File.WriteAllTextAsync(path, "old");

        await journal.RollbackAsync(CancellationToken.None);

        (await File.ReadAllTextAsync(path)).Should().Be("old");
    }

    [Fact]
    public async Task CrashAfterAppliedMutationReconcilesBeforeHashAndRollsBack()
    {
        string movies = Path.Combine(_root, "Movies");
        string path = Path.Combine(movies, "Movie.strm");
        Directory.CreateDirectory(movies);
        await File.WriteAllTextAsync(path, "old");
        var journal = await StartJournal(movies, _ => true);

        await journal.ReplaceTextAsync(path, "transaction", CancellationToken.None);
        await journal.RollbackAsync(CancellationToken.None);

        (await File.ReadAllTextAsync(path)).Should().Be("old");
    }

    [Fact]
    public async Task CommittingOneProviderDoesNotRequireAnotherProviderJournalToCommit()
    {
        string providerAMovies = Path.Combine(_root, "ProviderA");
        string providerBMovies = Path.Combine(_root, "ProviderB");
        Directory.CreateDirectory(providerAMovies);
        Directory.CreateDirectory(providerBMovies);
        string providerAFile = Path.Combine(providerAMovies, "A.strm");
        await File.WriteAllTextAsync(providerAFile, "old-a");

        var providerA = await StartJournal(providerAMovies, _ => true);
        await providerA.ReplaceTextAsync(providerAFile, "committed-a", CancellationToken.None);
        await providerA.CommitAsync(CancellationToken.None);

        var providerB = await StartJournal(providerBMovies, _ => true);
        await providerB.LeavePartialAsync(CancellationToken.None);

        await RecoverableSyncJournal.RecoverIncompleteAsync(_root, NullLogger.Instance, CancellationToken.None);

        (await File.ReadAllTextAsync(providerAFile)).Should().Be("committed-a");
    }

    [Fact]
    public async Task UserCreatedAndForeignSidecarsRemainUntouched()
    {
        string movies = Path.Combine(_root, "Movies");
        Directory.CreateDirectory(movies);
        string strm = Path.Combine(movies, "Movie.strm");
        await File.WriteAllTextAsync(strm, "http://provider.test/movie/u/p/1.mp4");
        string ownedNfo = Path.Combine(movies, "Movie.nfo");
        await NfoWriter.WriteMovieNfoAsync(
            ownedNfo,
            "Movie",
            null,
            null,
            null,
            1,
            2020,
            CancellationToken.None,
            recoveryJournal: null,
            providerId: "63ba5fcd-c8ce-421a-83e8-ba0b11030d53");
        string userNfo = Path.Combine(movies, "User.nfo");
        await File.WriteAllTextAsync(userNfo, "<movie><title>User</title></movie>");
        var journal = await StartJournal(movies, path =>
            path.EndsWith("strm", StringComparison.OrdinalIgnoreCase)
            && File.ReadAllText(path).Contains("provider.test", StringComparison.Ordinal));

        StrmSyncService.DeleteEpisodeSidecars(strm, journal, "63ba5fcd-c8ce-421a-83e8-ba0b11030d53");
        await journal.RollbackAsync(CancellationToken.None);

        File.Exists(ownedNfo).Should().BeTrue();
        File.Exists(userNfo).Should().BeTrue();
    }

    [Fact]
    public async Task ConcurrentDifferentDestinationWritesAreSerializedAndRecoverable()
    {
        string movies = Path.Combine(_root, "Movies");
        Directory.CreateDirectory(movies);
        string first = Path.Combine(movies, "First.strm");
        string second = Path.Combine(movies, "Second.strm");
        await File.WriteAllTextAsync(first, "old-first");
        await File.WriteAllTextAsync(second, "old-second");
        var journal = await StartJournal(movies, _ => true);

        await Task.WhenAll(
            journal.ReplaceTextAsync(first, "new-first", CancellationToken.None, categoryKeys: ["movie:1"]),
            journal.ReplaceTextAsync(second, "new-second", CancellationToken.None, categoryKeys: ["movie:2"]));
        await journal.RollbackAsync(CancellationToken.None);

        (await File.ReadAllTextAsync(first)).Should().Be("old-first");
        (await File.ReadAllTextAsync(second)).Should().Be("old-second");
    }

    [Fact]
    public async Task CorruptStartupJournalBlocksNewSynchronization()
    {
        string transactionDirectory = Path.Combine(_root, "xtream-library", ".transactions");
        Directory.CreateDirectory(transactionDirectory);
        await File.WriteAllTextAsync(Path.Combine(transactionDirectory, "corrupt.json"), "{}");

        bool blocked = await RecoverableSyncJournal.RecoverIncompleteAsync(
            _root,
            NullLogger.Instance,
            CancellationToken.None);

        blocked.Should().BeTrue();
    }

    [Fact]
    public async Task CanonicalCategoryKeysPreserveCompletedCategoryAndRollbackFailedCategory()
    {
        string movies = Path.Combine(_root, "Movies");
        string completed = Path.Combine(movies, "Completed.strm");
        string failed = Path.Combine(movies, "Failed.strm");
        Directory.CreateDirectory(movies);
        await File.WriteAllTextAsync(completed, "old-completed");
        await File.WriteAllTextAsync(failed, "old-failed");
        var journal = await StartJournal(movies, _ => true);

        await journal.ReplaceTextAsync(completed, "new-completed", CancellationToken.None, categoryKeys: ["movie:12"]);
        await journal.ReplaceTextAsync(failed, "new-failed", CancellationToken.None, categoryKeys: ["movie:13"]);
        journal.MarkCategoryCompleted("movie:12");
        journal.MarkCategoryFailed("movie:13");
        await journal.LeavePartialAsync(CancellationToken.None);
        await journal.RollbackAsync(CancellationToken.None);

        (await File.ReadAllTextAsync(completed)).Should().Be("new-completed");
        (await File.ReadAllTextAsync(failed)).Should().Be("old-failed");
    }

    [Fact]
    public async Task MoveDestinationBackupPreventsLostOriginalDestination()
    {
        string movies = Path.Combine(_root, "Movies");
        string source = Path.Combine(movies, "Source.strm");
        string destination = Path.Combine(movies, "Destination.strm");
        Directory.CreateDirectory(movies);
        await File.WriteAllTextAsync(source, "source");
        await File.WriteAllTextAsync(destination, "destination");
        var journal = await StartJournal(movies, _ => true);

        journal.Move(source, destination).Should().BeTrue();
        await journal.RollbackAsync(CancellationToken.None);

        (await File.ReadAllTextAsync(source)).Should().Be("source");
        (await File.ReadAllTextAsync(destination)).Should().Be("destination");
    }

    [Theory]
    [InlineData("unsupported-version")]
    [InlineData("invalid-provider")]
    [InlineData("empty-provider")]
    [InlineData("invalid-generation")]
    [InlineData("zero-generation")]
    [InlineData("negative-generation")]
    [InlineData("missing-provider")]
    [InlineData("missing-generation")]
    [InlineData("missing-roots")]
    [InlineData("missing-state")]
    [InlineData("missing-captured-files")]
    [InlineData("missing-operations")]
    public async Task InvalidJournalHeadersBlockRepeatedStartupAndPreserveJournal(string variant)
    {
        string movies = Path.Combine(_root, "Movies");
        Directory.CreateDirectory(movies);
        string path = Path.Combine(movies, "Movie.strm");
        await File.WriteAllTextAsync(path, "old");
        var journal = await StartJournal(movies, _ => true);
        await journal.ReplaceTextAsync(path, "new", CancellationToken.None);

        string journalPath = Directory.GetFiles(
            Path.Combine(_root, "xtream-library", ".transactions"),
            "*.json",
            SearchOption.TopDirectoryOnly).Should().ContainSingle().Subject;
        var json = JObject.Parse(await File.ReadAllTextAsync(journalPath));

        switch (variant)
        {
            case "unsupported-version":
                json["Version"] = 999;
                break;
            case "invalid-provider":
                json["ProviderId"] = "not-a-guid";
                break;
            case "empty-provider":
                json["ProviderId"] = string.Empty;
                break;
            case "invalid-generation":
                json["Generation"] = -1;
                break;
            case "zero-generation":
                json["Generation"] = 0;
                break;
            case "negative-generation":
                json["Generation"] = -42;
                break;
            case "missing-provider":
                json.Remove("ProviderId");
                break;
            case "missing-generation":
                json.Remove("Generation");
                break;
            case "missing-roots":
                json.Remove("Roots");
                break;
            case "missing-state":
                json.Remove("State");
                break;
            case "missing-captured-files":
                json.Remove("CapturedFiles");
                break;
            case "missing-operations":
                json.Remove("Operations");
                break;
        }

        string original = json.ToString();
        await File.WriteAllTextAsync(journalPath, original);

        bool first = await RecoverableSyncJournal.RecoverIncompleteAsync(
            _root,
            NullLogger.Instance,
            CancellationToken.None);
        bool second = await RecoverableSyncJournal.RecoverIncompleteAsync(
            _root,
            NullLogger.Instance,
            CancellationToken.None);

        first.Should().BeTrue();
        second.Should().BeTrue();
        (await File.ReadAllTextAsync(journalPath)).Should().Be(original);
        (await File.ReadAllTextAsync(path)).Should().Be("new");
        Directory.Exists(journalPath + ".backups").Should().BeTrue();
        File.Exists(journalPath + ".manual-recovery").Should().BeTrue();
    }

    [Fact]
    public async Task UnknownJournalFieldsRemainPreservedDuringValidRecovery()
    {
        string movies = Path.Combine(_root, "Movies");
        Directory.CreateDirectory(movies);
        string transactionDirectory = Path.Combine(_root, "xtream-library", ".transactions");
        Directory.CreateDirectory(transactionDirectory);
        string journalPath = Path.Combine(transactionDirectory, Guid.NewGuid().ToString("N") + "-1.json");
        var json = new JObject
        {
            ["Version"] = 1,
            ["ProviderId"] = Guid.NewGuid().ToString("N"),
            ["Generation"] = 1,
            ["State"] = "Applying",
            ["Roots"] = JArray.FromObject(new[] { movies }),
            ["CapturedFiles"] = new JArray(),
            ["CapturedDirectories"] = new JArray(),
            ["Operations"] = new JArray(),
            ["CompletedCategories"] = new JArray(),
            ["FailedCategories"] = new JArray(),
            ["FutureExtension"] = new JObject { ["value"] = "preserve-me" },
        };
        await File.WriteAllTextAsync(journalPath, json.ToString());

        bool blocked = await RecoverableSyncJournal.RecoverIncompleteAsync(
            _root,
            NullLogger.Instance,
            CancellationToken.None);

        blocked.Should().BeFalse();
        var recovered = JObject.Parse(await File.ReadAllTextAsync(journalPath));
        recovered["FutureExtension"]!["value"]!.Value<string>().Should().Be("preserve-me");
    }

    [Fact]
    public async Task CaptureOperationsAreSerializedWithReplacementAndCancellation()
    {
        string movies = Path.Combine(_root, "Movies");
        Directory.CreateDirectory(movies);
        string path = Path.Combine(movies, "Movie.strm");
        await File.WriteAllTextAsync(path, "old");
        var journal = await StartJournal(movies, _ => true);

        await Task.WhenAll(
            Task.Run(() => journal.CaptureExistingFile(path, CancellationToken.None)),
            journal.ReplaceTextAsync(path, "new", CancellationToken.None),
            Task.Run(() => journal.CaptureExistingDirectory(movies, "*.strm", CancellationToken.None)));

        Action cancelledCapture = () =>
            journal.CaptureExistingFile(path, new CancellationToken(true));
        cancelledCapture.Should().Throw<OperationCanceledException>();

        await journal.RollbackAsync(CancellationToken.None);
        (await File.ReadAllTextAsync(path)).Should().Be("old");
    }

    [Fact]
    public async Task InvalidJournalIsNotRepeatedAsSuccessfulRecovery()
    {
        string transactionDirectory = Path.Combine(_root, "xtream-library", ".transactions");
        Directory.CreateDirectory(transactionDirectory);
        await File.WriteAllTextAsync(Path.Combine(transactionDirectory, "invalid.json"), "{}");

        await RecoverableSyncJournal.RecoverIncompleteAsync(_root, NullLogger.Instance, CancellationToken.None);

        File.Exists(Path.Combine(transactionDirectory, "invalid.json.manual-recovery")).Should().BeTrue();
    }

    [Fact]
    public async Task MarkerWriteFailureStillBlocksAndPreservesOriginalJournal()
    {
        string movies = Path.Combine(_root, "Movies");
        Directory.CreateDirectory(movies);
        var journal = await StartJournal(movies, _ => true);
        await journal.ReplaceTextAsync(Path.Combine(movies, "Movie.strm"), "new", CancellationToken.None);

        string journalPath = Directory.GetFiles(
            Path.Combine(_root, "xtream-library", ".transactions"),
            "*.json",
            SearchOption.TopDirectoryOnly).Should().ContainSingle().Subject;
        var json = JObject.Parse(await File.ReadAllTextAsync(journalPath));
        json["Version"] = 999;
        string original = json.ToString();
        await File.WriteAllTextAsync(journalPath, original);

        Directory.CreateDirectory(journalPath + ".manual-recovery");
        bool blocked = await RecoverableSyncJournal.RecoverIncompleteAsync(
            _root,
            NullLogger.Instance,
            CancellationToken.None);

        blocked.Should().BeTrue();
        (await File.ReadAllTextAsync(journalPath)).Should().Be(original);
        Directory.Exists(journalPath + ".manual-recovery").Should().BeTrue();
        Directory.Exists(journalPath + ".backups").Should().BeTrue();
    }

    [Fact]
    public async Task MarkerCreatedThenRepeatedStartupRemainsBlockedAndPreservesJournal()
    {
        string movies = Path.Combine(_root, "Movies");
        Directory.CreateDirectory(movies);
        var journal = await StartJournal(movies, _ => true);
        await journal.ReplaceTextAsync(Path.Combine(movies, "Movie.strm"), "new", CancellationToken.None);

        string journalPath = Directory.GetFiles(
            Path.Combine(_root, "xtream-library", ".transactions"),
            "*.json",
            SearchOption.TopDirectoryOnly).Should().ContainSingle().Subject;
        var json = JObject.Parse(await File.ReadAllTextAsync(journalPath));
        json["Generation"] = -1;
        string original = json.ToString();
        await File.WriteAllTextAsync(journalPath, original);

        bool first = await RecoverableSyncJournal.RecoverIncompleteAsync(
            _root,
            NullLogger.Instance,
            CancellationToken.None);
        bool second = await RecoverableSyncJournal.RecoverIncompleteAsync(
            _root,
            NullLogger.Instance,
            CancellationToken.None);

        first.Should().BeTrue();
        second.Should().BeTrue();
        (await File.ReadAllTextAsync(journalPath)).Should().Be(original);
        File.Exists(journalPath + ".manual-recovery").Should().BeTrue();
        Directory.Exists(journalPath + ".backups").Should().BeTrue();
    }

    [Fact]
    public async Task AssessmentBlocksOnlyJournalProviderAndNotValidSecondaryProvider()
    {
        string providerAMovies = Path.Combine(_root, "provider-a", "Movies");
        Directory.CreateDirectory(providerAMovies);
        var journal = await StartJournal(providerAMovies, _ => true);
        await journal.ReplaceTextAsync(Path.Combine(providerAMovies, "A.strm"), "new", CancellationToken.None);
        await journal.LeavePartialAsync(CancellationToken.None);
        RemoveJournalBackups();

        string journalPath = Directory.GetFiles(
            Path.Combine(_root, "xtream-library", ".transactions"),
            "*.json",
            SearchOption.TopDirectoryOnly).Should().ContainSingle().Subject;
        var json = JObject.Parse(await File.ReadAllTextAsync(journalPath));
        string providerA = json["ProviderId"]!.Value<string>()!;
        string providerB = Guid.NewGuid().ToString("N");
        var knownRoots = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.OrdinalIgnoreCase)
        {
            [providerA] = [providerAMovies],
            [providerB] = [Path.Combine(_root, "provider-b", "Movies")],
        };

        var assessment = await RecoverableSyncJournal.AssessAndRecoverAsync(
            _root,
            NullLogger.Instance,
            CancellationToken.None,
            knownRoots);

        assessment.GlobalBlockReason.Should().BeNull();
        assessment.IsProviderBlocked(providerA).Should().BeTrue();
        assessment.IsProviderBlocked(providerB).Should().BeFalse();
    }

    [Fact]
    public async Task AssessmentAllowsProviderAAndCWhenProviderBIsBlocked()
    {
        string providerBMovies = Path.Combine(_root, "provider-b", "Movies");
        Directory.CreateDirectory(providerBMovies);
        var journal = await StartJournal(providerBMovies, _ => true);
        await journal.ReplaceTextAsync(Path.Combine(providerBMovies, "B.strm"), "new", CancellationToken.None);
        await journal.LeavePartialAsync(CancellationToken.None);
        RemoveJournalBackups();

        string journalPath = Directory.GetFiles(
            Path.Combine(_root, "xtream-library", ".transactions"),
            "*.json",
            SearchOption.TopDirectoryOnly).Should().ContainSingle().Subject;
        var json = JObject.Parse(await File.ReadAllTextAsync(journalPath));
        string providerB = json["ProviderId"]!.Value<string>()!;
        string providerA = Guid.NewGuid().ToString("N");
        string providerC = Guid.NewGuid().ToString("N");
        var knownRoots = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.OrdinalIgnoreCase)
        {
            [providerA] = [Path.Combine(_root, "provider-a", "Movies")],
            [providerB] = [providerBMovies],
            [providerC] = [Path.Combine(_root, "provider-c", "Movies")],
        };

        var assessment = await RecoverableSyncJournal.AssessAndRecoverAsync(
            _root,
            NullLogger.Instance,
            CancellationToken.None,
            knownRoots);

        assessment.IsProviderBlocked(providerA).Should().BeFalse();
        assessment.IsProviderBlocked(providerB).Should().BeTrue();
        assessment.IsProviderBlocked(providerC).Should().BeFalse();
    }

    [Fact]
    public async Task AssessmentBlocksAllProvidersSharingJournalRoots()
    {
        string sharedMovies = Path.Combine(_root, "shared", "Movies");
        Directory.CreateDirectory(sharedMovies);
        var journal = await StartJournal(sharedMovies, _ => true);
        await journal.ReplaceTextAsync(Path.Combine(sharedMovies, "A.strm"), "new", CancellationToken.None);
        await journal.LeavePartialAsync(CancellationToken.None);
        RemoveJournalBackups();

        string journalPath = Directory.GetFiles(
            Path.Combine(_root, "xtream-library", ".transactions"),
            "*.json",
            SearchOption.TopDirectoryOnly).Should().ContainSingle().Subject;
        var json = JObject.Parse(await File.ReadAllTextAsync(journalPath));
        string providerA = json["ProviderId"]!.Value<string>()!;
        string providerB = Guid.NewGuid().ToString("N");
        var knownRoots = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.OrdinalIgnoreCase)
        {
            [providerA] = [sharedMovies],
            [providerB] = [sharedMovies],
        };

        var assessment = await RecoverableSyncJournal.AssessAndRecoverAsync(
            _root,
            NullLogger.Instance,
            CancellationToken.None,
            knownRoots);

        assessment.IsProviderBlocked(providerA).Should().BeTrue();
        assessment.IsProviderBlocked(providerB).Should().BeTrue();
    }

    [Fact]
    public async Task AssessmentUsesStableProviderIdentityAcrossReorder()
    {
        string providerAMovies = Path.Combine(_root, "provider-a", "Movies");
        Directory.CreateDirectory(providerAMovies);
        var journal = await StartJournal(providerAMovies, _ => true);
        await journal.ReplaceTextAsync(Path.Combine(providerAMovies, "A.strm"), "new", CancellationToken.None);
        await journal.LeavePartialAsync(CancellationToken.None);
        RemoveJournalBackups();

        string journalPath = Directory.GetFiles(
            Path.Combine(_root, "xtream-library", ".transactions"),
            "*.json",
            SearchOption.TopDirectoryOnly).Should().ContainSingle().Subject;
        var json = JObject.Parse(await File.ReadAllTextAsync(journalPath));
        string providerA = json["ProviderId"]!.Value<string>()!;
        string providerB = Guid.NewGuid().ToString("N");
        var reorderedRoots = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.OrdinalIgnoreCase)
        {
            [providerB] = [Path.Combine(_root, "provider-b", "Movies")],
            [providerA] = [providerAMovies],
        };

        var assessment = await RecoverableSyncJournal.AssessAndRecoverAsync(
            _root,
            NullLogger.Instance,
            CancellationToken.None,
            reorderedRoots);

        assessment.IsProviderBlocked(providerA).Should().BeTrue();
        assessment.IsProviderBlocked(providerB).Should().BeFalse();
    }

    private void RemoveJournalBackups()
    {
        string transactionDirectory = Path.Combine(_root, "xtream-library", ".transactions");
        foreach (string backups in Directory.EnumerateDirectories(transactionDirectory, "*.backups", SearchOption.TopDirectoryOnly))
        {
            Directory.Delete(backups, recursive: true);
        }
    }

    private async Task<RecoverableSyncJournal> StartJournal(
        string movies,
        Func<string, bool> ownsFile)
    {
        var journal = new RecoverableSyncJournal(
            _root,
            Guid.NewGuid().ToString("N"),
            DateTime.UtcNow.Ticks,
            [movies],
            ownsFile,
            NullLogger.Instance);
        await journal.StartAsync(CancellationToken.None);
        return journal;
    }
}
