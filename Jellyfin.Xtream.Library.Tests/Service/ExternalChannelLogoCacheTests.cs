// Copyright (C) 2024  Roland Breitschaft
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net;
using System.Net.Http;
using Jellyfin.Xtream.Library.Service;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public sealed class ExternalChannelLogoCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "logo-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeHandler _handler = new();

    [Fact]
    public async Task Refresh_UsesDigestAndInterval_ThenDetectsChangedBytes()
    {
        var firstBytes = Image(SKColors.Red);
        _handler.Bytes = firstBytes;
        using var cache = Create();
        var first = await cache.RefreshAsync("https://example.com/logo", TimeSpan.FromDays(1), default);
        Assert.NotNull(first);
        Assert.Equal("image/png", first.ContentType);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(firstBytes)), first.Id);
        Assert.Equal(first.Id, cache.GetById(first.Id)!.Id);

        _handler.Bytes = Image(SKColors.Blue);
        var skipped = await cache.RefreshAsync("https://example.com/logo", TimeSpan.FromDays(1), default);
        Assert.Equal(first.Id, skipped!.Id);
        Assert.Equal(1, _handler.Requests);
        var second = await cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default);
        Assert.NotEqual(first.Id, second!.Id);
        Assert.Equal(2, _handler.Requests);
        Assert.Equal(first.Id, cache.GetById(first.Id)!.Id);
        Assert.Equal(second.Bytes, cache.GetById(second.Id)!.Bytes);
    }

    [Fact]
    public async Task Refresh_UnchangedBytesAndRestart_PreserveIdentityAndInterval()
    {
        _handler.Bytes = Image(SKColors.Red);
        string id;
        using (var cache = Create())
        {
            var first = await cache.RefreshAsync("https://example.com/a?token=secret", TimeSpan.Zero, default);
            id = first!.Id;
            var second = await cache.RefreshAsync("https://example.com/a?token=secret", TimeSpan.Zero, default);
            Assert.Equal(id, second!.Id);
        }

        using var restarted = Create();
        Assert.Equal(id, restarted.GetById(id)!.Id);
        var loaded = await restarted.RefreshAsync("https://example.com/a?token=secret", TimeSpan.FromDays(1), default);
        Assert.Equal(id, loaded!.Id);
        Assert.Equal(2, _handler.Requests);
        foreach (var file in Directory.GetFiles(_root, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain("secret", Path.GetFileName(file));
            Assert.DoesNotContain("secret", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(file)));
        }
    }

    [Fact]
    public async Task Refresh_FailureOrInvalidImage_PreservesLastGoodAndLogs()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        _handler.Bytes = Image(SKColors.Red);
        var logger = new RecordingLogger();
        using var cache = new ExternalChannelLogoCache(_root, logger, _handler, () => now);
        var good = await cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default);
        _handler.Status = HttpStatusCode.InternalServerError;
        Assert.Equal(good!.Id, (await cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default))!.Id);
        _handler.Status = HttpStatusCode.OK;
        _handler.Bytes = new byte[] { 137, 80, 78, 71, 0 };
        now = now.AddMinutes(5);
        Assert.Equal(good.Id, (await cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default))!.Id);
        Assert.True(logger.Warnings >= 2);
        Assert.Equal(good.Id, cache.GetById(good.Id)!.Id);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://user:password@example.com/logo")]
    [InlineData("not a url")]
    public async Task Refresh_InvalidUrl_NeverFetches(string url)
    {
        using var cache = Create();
        Assert.Null(await cache.RefreshAsync(url, TimeSpan.Zero, default));
        Assert.Equal(0, _handler.Requests);
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.2.3.4", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("192.0.2.1", false)]
    [InlineData("::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2002:7f00:1::1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700:4700::1111", true)]
    public void AddressPolicy_RejectsNonPublicAndMappedAddresses(string address, bool expected)
    {
        Assert.Equal(expected, ExternalChannelLogoCache.IsPublicAddress(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("https://user:password@example.net/redirect")]
    [InlineData("file:///etc/passwd")]
    [InlineData("http://example.net/redirect")]
    public async Task Refresh_RejectsUnsafeRedirectBeforeFollowing(string location)
    {
        _handler.Status = HttpStatusCode.Redirect;
        _handler.Location = new Uri(location);
        using var cache = Create();
        Assert.Null(await cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default));
        Assert.Equal(1, _handler.Requests);
    }

    [Fact]
    public async Task Refresh_LimitsRedirectsAndImageBytes()
    {
        _handler.Status = HttpStatusCode.Redirect;
        _handler.Location = new Uri("/next", UriKind.Relative);
        using var cache = Create();
        Assert.Null(await cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default));
        Assert.Equal(6, _handler.Requests);
        _handler.Status = HttpStatusCode.OK;
        _handler.Bytes = new byte[(1024 * 1024) + 1];
        Assert.Null(await cache.RefreshAsync("https://example.com/large", TimeSpan.Zero, default));
    }

    [Fact]
    public async Task Refresh_RejectsOversizedDecodedDimensions()
    {
        using var bitmap = new SKBitmap(2049, 1);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        _handler.Bytes = data.ToArray();
        using var cache = Create();
        Assert.Null(await cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default));
    }

    [Fact]
    public async Task GetById_RejectsInvalidDigestAndCorruptedEntry()
    {
        _handler.Bytes = Image(SKColors.Red);
        using var cache = Create();
        var good = await cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default);
        Assert.Null(cache.GetById("../" + good!.Id));
        Assert.Null(cache.GetById(good.Id.ToUpperInvariant()));
        var path = Assert.Single(Directory.GetFiles(Path.Combine(_root, "images")));
        var data = File.ReadAllBytes(path);
        data[0] ^= 0xff;
        File.WriteAllBytes(path, data);
        Assert.Null(cache.GetById(good.Id));
    }

    [Fact]
    public async Task Refresh_AtTwentyFourHourBoundary_HandlesChangedAndUnchangedBytes()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        _handler.Bytes = Image(SKColors.Red);
        using var cache = new ExternalChannelLogoCache(_root, NullLogger<ExternalChannelLogoCache>.Instance, _handler, () => now);
        var first = await cache.RefreshAsync("https://example.com/logo", TimeSpan.FromDays(1), default);
        now = now.AddHours(24).AddTicks(-1);
        Assert.Equal(first!.Id, (await cache.RefreshAsync("https://example.com/logo", TimeSpan.FromDays(1), default))!.Id);
        Assert.Equal(1, _handler.Requests);
        now = now.AddTicks(1);
        Assert.Equal(first.Id, (await cache.RefreshAsync("https://example.com/logo", TimeSpan.FromDays(1), default))!.Id);
        Assert.Equal(2, _handler.Requests);
        now = now.AddHours(24);
        _handler.Bytes = Image(SKColors.Blue);
        var changed = await cache.RefreshAsync("https://example.com/logo", TimeSpan.FromDays(1), default);
        Assert.NotEqual(first.Id, changed!.Id);
        Assert.Equal(3, _handler.Requests);
        Assert.Equal(first.Id, cache.GetById(first.Id)!.Id);
    }

    [Fact]
    public async Task Refresh_ThousandsOfUrls_AllRemainAddressable()
    {
        _handler.Bytes = Image(SKColors.Red);
        using var cache = Create();
        for (var i = 0; i < 2000; i++)
        {
            Assert.NotNull(await cache.RefreshAsync("https://example.com/" + i, TimeSpan.FromDays(1), default));
        }

        Assert.Equal(2000, Directory.GetFiles(Path.Combine(_root, "urls")).Length);
        Assert.NotNull(await cache.RefreshAsync("https://example.com/0", TimeSpan.FromDays(1), default));
        Assert.Equal(2000, _handler.Requests);
    }

    [Fact]
    public async Task GetById_DoesNotWaitForSlowDownload()
    {
        _handler.Bytes = Image(SKColors.Red);
        using var cache = Create();
        var logo = await cache.RefreshAsync("https://example.com/logo", TimeSpan.FromDays(1), default);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.Wait = async token =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        var pending = cache.RefreshAsync("https://example.com/slow", TimeSpan.FromDays(1), default);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var lookup = Task.Run(() => cache.GetById(logo!.Id));
            Assert.NotNull(await lookup.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(pending.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await pending;
        }
    }

    [Fact]
    public async Task Refresh_ConcurrentSameUrl_CoalescesEvenWhenIntervalIsZero()
    {
        _handler.Bytes = Image(SKColors.Red);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.Wait = async token =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        using var cache = Create();
        var first = cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default);
        release.TrySetResult();
        Assert.Equal((await first)!.Id, (await second)!.Id);
        Assert.Equal(1, _handler.Requests);
    }

    [Fact]
    public async Task CapacityLimit_PreservesImagesWhenCleanupIsUnavailable()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var logger = new RecordingLogger();
        _handler.Bytes = Image(SKColors.Red);
        using var cache = new ExternalChannelLogoCache(_root, logger, _handler, () => now, imageLimit: 2);
        var red = await cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default);
        _handler.Bytes = Image(SKColors.Blue);
        now = now.AddDays(1);
        var blue = await cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default);
        _handler.Bytes = Image(SKColors.Green);
        now = now.AddHours(1);
        var blocked = await cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default);
        Assert.Equal(blue!.Id, blocked!.Id);
        Assert.True(logger.Warnings > 0);
        Assert.NotNull(cache.GetById(red!.Id));
        now = now.AddDays(8);
        var stillBlocked = await cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default);
        Assert.Equal(blue.Id, stillBlocked!.Id);
        Assert.NotNull(cache.GetById(red.Id));
        Assert.NotNull(cache.GetById(blue.Id));
    }

    [Fact]
    public async Task UrlCapacityLimit_DoesNotRemoveOldRecords()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        _handler.Bytes = Image(SKColors.Red);
        using var cache = new ExternalChannelLogoCache(_root, NullLogger<ExternalChannelLogoCache>.Instance, _handler, () => now, urlLimit: 2);
        var old = await cache.RefreshAsync("https://example.com/old", TimeSpan.FromDays(365), default);
        _handler.Bytes = Image(SKColors.Blue);
        var active = await cache.RefreshAsync("https://example.com/active", TimeSpan.FromDays(365), default);
        now = now.AddDays(181);
        Assert.Equal(active!.Id, (await cache.RefreshAsync("https://example.com/active", TimeSpan.FromDays(365), default))!.Id);
        _handler.Bytes = Image(SKColors.Green);
        var added = await cache.RefreshAsync("https://example.com/new", TimeSpan.FromDays(365), default);
        Assert.Null(added);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(_root, "urls")).Length);
        var oldKey = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("https://example.com/old")));
        Assert.True(File.Exists(Path.Combine(_root, "urls", oldKey + ".url")));
        Assert.NotNull(cache.GetById(old!.Id));
        Assert.Equal(active.Id, (await cache.RefreshAsync("https://example.com/active", TimeSpan.FromDays(365), default))!.Id);
        Assert.Equal(3, _handler.Requests);
    }

    [Fact]
    public async Task StagingCapacity_PreservesUnknownFilesAndLastGoodAcrossRestart()
    {
        _handler.Bytes = Image(SKColors.Red);
        string id;
        using (var cache = Create())
        {
            id = (await cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default))!.Id;
        }

        var urls = Path.Combine(_root, "urls");
        for (var i = 0; i < 128; i++)
        {
            File.WriteAllText(Path.Combine(urls, ".stage-" + i), "foreign");
        }

        _handler.Bytes = Image(SKColors.Blue);
        using var restarted = Create();
        var previous = await restarted.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default);
        Assert.Equal(id, previous!.Id);
        Assert.NotNull(restarted.GetById(id));
        Assert.Equal(128, Directory.GetFiles(urls, ".stage-*").Length);
    }

    [Fact]
    public async Task FailedRefresh_BacksOffForFiveMinutesWithoutLosingLastGood()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        _handler.Bytes = Image(SKColors.Red);
        var logger = new RecordingLogger();
        using var cache = new ExternalChannelLogoCache(_root, logger, _handler, () => now);
        var first = await cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default);
        _handler.Status = HttpStatusCode.InternalServerError;
        Assert.Equal(first!.Id, (await cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default))!.Id);
        now = now.AddMinutes(5).AddTicks(-1);
        _handler.Status = HttpStatusCode.OK;
        _handler.Bytes = Image(SKColors.Blue);
        Assert.Equal(first.Id, (await cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default))!.Id);
        Assert.Equal(2, _handler.Requests);
        Assert.True(logger.Warnings >= 2);
        now = now.AddTicks(1);
        var retried = await cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, default);
        Assert.NotEqual(first.Id, retried!.Id);
        Assert.Equal(3, _handler.Requests);
    }

    [Fact]
    public async Task FailedHostStopsFurtherDownloadsForGuideRefreshButKeepsCachedLogos()
    {
        _handler.Bytes = Image(SKColors.Red);
        using var cache = Create();
        var good = await cache.RefreshAsync("https://example.com/existing", TimeSpan.Zero, default);
        var breaker = new ArtworkHostBreaker();
        _handler.Status = HttpStatusCode.InternalServerError;

        for (var i = 0; i < 10; i++)
        {
            Assert.Null(await cache.RefreshAsync("https://example.com/" + i, TimeSpan.Zero, breaker, default));
        }

        var previous = await cache.RefreshAsync("https://example.com/existing", TimeSpan.Zero, breaker, default);
        Assert.Equal(good!.Id, previous!.Id);
        Assert.Equal(1 + ArtworkHostBreaker.FailureThreshold, _handler.Requests);
    }

    [Fact]
    public async Task MissingIndividualLogosDoNotTripHostBreaker()
    {
        _handler.Status = HttpStatusCode.NotFound;
        using var cache = Create();
        var breaker = new ArtworkHostBreaker();
        for (var i = 0; i < 6; i++)
        {
            Assert.Null(await cache.RefreshAsync("https://example.com/" + i, TimeSpan.Zero, breaker, default));
        }

        Assert.Equal(6, _handler.Requests);
    }

    [Fact]
    public async Task Refresh_PropagatesCancellation()
    {
        using var cache = Create();
        using var source = new CancellationTokenSource();
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.RefreshAsync("https://example.com/logo", TimeSpan.Zero, source.Token));
        Assert.Equal(0, _handler.Requests);
    }

    [Fact]
    public async Task Reconcile_RetainsActiveAndCollectsReplacedAcrossRestart()
    {
        var owner = new ExternalLogoOwner("source?secret", "provider", 1, "channel?secret");
        _handler.Bytes = Image(SKColors.Red);
        string oldId;
        string currentId;
        using (var cache = Create())
        {
            cache.Reconcile(new[] { owner }, default);
            oldId = (await cache.RefreshAsync("https://example.com/a?token=secret", TimeSpan.Zero, null, owner, default))!.Id;
            _handler.Bytes = Image(SKColors.Blue);
            currentId = (await cache.RefreshAsync("https://example.com/a?token=secret", TimeSpan.Zero, null, owner, default))!.Id;
            Assert.NotNull(cache.GetById(oldId));
        }

        using var restarted = Create();
        restarted.Reconcile(new[] { owner }, default);
        Assert.Null(restarted.GetById(oldId));
        Assert.NotNull(restarted.GetById(currentId));
        var ledger = File.ReadAllText(Path.Combine(_root, "ownership.json"));
        Assert.DoesNotContain("secret", ledger);
        restarted.Reconcile(Array.Empty<ExternalLogoOwner>(), default);
        Assert.Null(restarted.GetById(currentId));
    }

    [Fact]
    public async Task Reconcile_SharedContentAndCoalescedOwnersAreProtected()
    {
        var firstOwner = new ExternalLogoOwner("a", "provider", 1, "channel");
        var secondOwner = new ExternalLogoOwner("b", "provider", 2, "channel");
        _handler.Bytes = Image(SKColors.Red);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.Wait = async token =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        using var cache = Create();
        cache.Reconcile(new[] { firstOwner, secondOwner }, default);
        var first = cache.RefreshAsync("https://example.com/shared", TimeSpan.Zero, null, firstOwner, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = cache.RefreshAsync("https://example.com/shared", TimeSpan.Zero, null, secondOwner, default);
        release.SetResult();
        var id = (await first)!.Id;
        Assert.Equal(id, (await second)!.Id);
        cache.Reconcile(new[] { secondOwner }, default);
        Assert.NotNull(cache.GetById(id));
        cache.Reconcile(Array.Empty<ExternalLogoOwner>(), default);
        Assert.Null(cache.GetById(id));
    }

    [Fact]
    public async Task Reconcile_SharedContentAcrossDifferentUrlsIsProtected()
    {
        var firstOwner = new ExternalLogoOwner("a", "provider", 1, "channel");
        var secondOwner = new ExternalLogoOwner("b", "provider", 2, "channel");
        _handler.Bytes = Image(SKColors.Red);
        using var cache = Create();
        cache.Reconcile(new[] { firstOwner, secondOwner }, default);
        var id = (await cache.RefreshAsync("https://example.com/a", TimeSpan.Zero, null, firstOwner, default))!.Id;
        Assert.Equal(id, (await cache.RefreshAsync("https://example.com/b", TimeSpan.Zero, null, secondOwner, default))!.Id);
        cache.Reconcile(new[] { secondOwner }, default);
        Assert.NotNull(cache.GetById(id));
        cache.Reconcile(Array.Empty<ExternalLogoOwner>(), default);
        Assert.Null(cache.GetById(id));
    }

    [Fact]
    public async Task Reconcile_ThousandsOfMappingsRetainSharedLogo()
    {
        var owners = Enumerable.Range(1, 1000)
            .Select(i => new ExternalLogoOwner("source", "provider", i, "channel-" + i))
            .ToArray();
        _handler.Bytes = Image(SKColors.Red);
        using var cache = Create();
        cache.Reconcile(owners, default);
        string? id = null;
        foreach (var owner in owners)
        {
            id = (await cache.RefreshAsync("https://example.com/shared", TimeSpan.FromDays(1), null, owner, default))!.Id;
        }

        Assert.Equal(1, _handler.Requests);
        cache.Reconcile(new[] { owners[^1] }, default);
        Assert.NotNull(cache.GetById(id!));
        cache.Reconcile(Array.Empty<ExternalLogoOwner>(), default);
        Assert.Null(cache.GetById(id!));
    }

    [Fact]
    public async Task Refresh_FailedChangedUrlRetainsOwnerLogo()
    {
        var owner = new ExternalLogoOwner("source", "provider", 1, "channel");
        _handler.Bytes = Image(SKColors.Red);
        using var cache = Create();
        cache.Reconcile(new[] { owner }, default);
        var first = await cache.RefreshAsync("https://example.com/old", TimeSpan.Zero, null, owner, default);
        _handler.Status = HttpStatusCode.InternalServerError;
        Assert.Equal(first!.Id, (await cache.RefreshAsync("https://example.com/new", TimeSpan.Zero, null, owner, default))!.Id);
        Assert.Contains("last-known-good", File.ReadAllText(Path.Combine(_root, "ownership.json")));
        cache.Reconcile(new[] { owner }, default);
        Assert.NotNull(cache.GetById(first.Id));
        cache.Dispose();
        using var restarted = Create();
        restarted.Reconcile(new[] { owner }, default);
        Assert.Equal(first.Id, (await restarted.RefreshAsync("https://example.com/new", TimeSpan.Zero, null, owner, default))!.Id);
    }

    [Fact]
    public async Task Reconcile_PreventsInflightResurrection()
    {
        var owner = new ExternalLogoOwner("source", "provider", 1, "channel");
        _handler.Bytes = Image(SKColors.Red);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.Wait = async token =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        using var cache = Create();
        cache.Reconcile(new[] { owner }, default);
        var pending = cache.RefreshAsync("https://example.com/a", TimeSpan.Zero, null, owner, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cache.Reconcile(Array.Empty<ExternalLogoOwner>(), default);
        release.SetResult();
        Assert.Null(await pending);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "images"), "*.img"));
    }

    [Fact]
    public async Task Reconcile_CorruptLedgerAndLegacyFilesArePreserved()
    {
        var owner = new ExternalLogoOwner("source", "provider", 1, "channel");
        _handler.Bytes = Image(SKColors.Red);
        string id;
        using (var cache = Create())
        {
            cache.Reconcile(new[] { owner }, default);
            id = (await cache.RefreshAsync("https://example.com/a", TimeSpan.Zero, null, owner, default))!.Id;
        }

        File.WriteAllText(Path.Combine(_root, "ownership.json"), "{bad");
        using var restarted = Create();
        restarted.Reconcile(Array.Empty<ExternalLogoOwner>(), default);
        Assert.NotNull(restarted.GetById(id));
        Assert.Equal("{bad", File.ReadAllText(Path.Combine(_root, "ownership.json")));
    }

    [Fact]
    public async Task Reconcile_DoesNotAdoptLegacyOrUnprovenFiles()
    {
        _handler.Bytes = Image(SKColors.Red);
        string id;
        using (var cache = Create())
        {
            id = (await cache.RefreshAsync("https://example.com/legacy", TimeSpan.Zero, default))!.Id;
        }

        var owner = new ExternalLogoOwner("source", "provider", 1, "channel");
        using var restarted = Create();
        restarted.Reconcile(new[] { owner }, default);
        Assert.Equal(id, (await restarted.RefreshAsync("https://example.com/legacy", TimeSpan.FromDays(1), null, owner, default))!.Id);
        restarted.Reconcile(Array.Empty<ExternalLogoOwner>(), default);
        Assert.NotNull(restarted.GetById(id));
    }

    [Fact]
    public async Task Reconcile_OnlyRemovesControlledStagesAndRejectsSymlinkCandidate()
    {
        var owner = new ExternalLogoOwner("source", "provider", 1, "channel");
        _handler.Bytes = Image(SKColors.Red);
        using var cache = Create();
        cache.Reconcile(new[] { owner }, default);
        var id = (await cache.RefreshAsync("https://example.com/a", TimeSpan.Zero, null, owner, default))!.Id;
        var images = Path.Combine(_root, "images");
        var controlled = Path.Combine(images, ".stage-" + Guid.NewGuid().ToString("N"));
        var unknown = Path.Combine(images, ".stage-not-a-guid");
        File.WriteAllText(controlled, "stage");
        File.WriteAllText(unknown, "keep");
        var image = Path.Combine(images, id + ".img");
        File.Delete(image);
        File.CreateSymbolicLink(image, unknown);
        cache.Reconcile(Array.Empty<ExternalLogoOwner>(), default);
        Assert.False(File.Exists(controlled));
        Assert.True(File.Exists(unknown));
        Assert.NotNull(new FileInfo(image).LinkTarget);
    }

    [Fact]
    public async Task Reconcile_SymlinkRootIsNonFatalAndNeverTraversed()
    {
        var outside = Path.Combine(AppContext.BaseDirectory, "logo-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(_root, outside);
        try
        {
            using var cache = Create();
            cache.Reconcile(Array.Empty<ExternalLogoOwner>(), default);
            _handler.Bytes = Image(SKColors.Red);
            Assert.Null(await cache.RefreshAsync("https://example.com/a", TimeSpan.Zero, default));
            Assert.Empty(Directory.GetFileSystemEntries(outside));
        }
        finally
        {
            Directory.Delete(_root);
            Directory.Delete(outside);
        }
    }

    [Fact]
    public async Task Cache_AllowsSymlinkedDataAreaWhenDedicatedRootIsNotALink()
    {
        var target = Path.Combine(_root, "data");
        var parent = Path.Combine(_root, "linked-data");
        Directory.CreateDirectory(target);
        Directory.CreateSymbolicLink(parent, target);
        _handler.Bytes = Image(SKColors.Red);
        using var cache = new ExternalChannelLogoCache(
            Path.Combine(parent, "external-channel-logos"),
            NullLogger<ExternalChannelLogoCache>.Instance,
            _handler);
        var owner = new ExternalLogoOwner("source", "provider", 1, "channel");

        cache.Reconcile(new[] { owner }, default);
        var logo = await cache.RefreshAsync("https://example.com/a", TimeSpan.Zero, null, owner, default);

        Assert.NotNull(logo);
        cache.Reconcile(Array.Empty<ExternalLogoOwner>(), default);
        Assert.Null(cache.GetById(logo!.Id));
    }

    [Fact]
    public async Task Reconcile_LegacyUsePermanentlyProtectsPreviouslyOwnedBlob()
    {
        var owner = new ExternalLogoOwner("source", "provider", 1, "channel");
        _handler.Bytes = Image(SKColors.Red);
        string id;
        using (var cache = Create())
        {
            cache.Reconcile(new[] { owner }, default);
            id = (await cache.RefreshAsync("https://example.com/a", TimeSpan.Zero, null, owner, default))!.Id;
            Assert.Equal(id, (await cache.RefreshAsync("https://example.com/a", TimeSpan.FromDays(1), default))!.Id);
        }

        using var restarted = Create();
        restarted.Reconcile(Array.Empty<ExternalLogoOwner>(), default);
        Assert.NotNull(restarted.GetById(id));
    }

    [Fact]
    public async Task Reconcile_ExternallyCorruptedLiveLedgerDisablesDeletion()
    {
        var owner = new ExternalLogoOwner("source", "provider", 1, "channel");
        _handler.Bytes = Image(SKColors.Red);
        using var cache = Create();
        cache.Reconcile(new[] { owner }, default);
        var id = (await cache.RefreshAsync("https://example.com/a", TimeSpan.Zero, null, owner, default))!.Id;
        File.WriteAllText(Path.Combine(_root, "ownership.json"), "corrupt");
        var stage = Path.Combine(_root, ".stage-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(stage, "preserve");
        cache.Reconcile(Array.Empty<ExternalLogoOwner>(), default);
        Assert.NotNull(cache.GetById(id));
        Assert.Equal("corrupt", File.ReadAllText(Path.Combine(_root, "ownership.json")));
        Assert.True(File.Exists(stage));
    }

    [Fact]
    public async Task Reconcile_ChildDirectorySymlinkAndMalformedForeignRecordFailClosed()
    {
        var owner = new ExternalLogoOwner("source", "provider", 1, "channel");
        _handler.Bytes = Image(SKColors.Red);
        using var cache = Create();
        cache.Reconcile(new[] { owner }, default);
        var id = (await cache.RefreshAsync("https://example.com/a", TimeSpan.Zero, null, owner, default))!.Id;
        var urls = Path.Combine(_root, "urls");
        var invalid = Path.Combine(urls, "foreign.url");
        File.WriteAllText(invalid, "unknown");
        cache.Reconcile(Array.Empty<ExternalLogoOwner>(), default);
        Assert.NotNull(cache.GetById(id));
        Assert.True(File.Exists(invalid));
        Directory.Move(urls, urls + "-saved");
        Directory.CreateSymbolicLink(urls, urls + "-saved");
        cache.Reconcile(Array.Empty<ExternalLogoOwner>(), default);
        Assert.Null(await cache.RefreshAsync("https://example.com/b", TimeSpan.Zero, null, owner, default));
        Assert.True(File.Exists(invalid));
    }

    [Fact]
    public async Task Reconcile_StorageFailureLeavesActiveDataAndDoesNotDelete()
    {
        var owner = new ExternalLogoOwner("source", "provider", 1, "channel");
        _handler.Bytes = Image(SKColors.Red);
        var logger = new RecordingLogger();
        using var cache = new ExternalChannelLogoCache(_root, logger, _handler);
        cache.Reconcile(new[] { owner }, default);
        var id = (await cache.RefreshAsync("https://example.com/a", TimeSpan.Zero, null, owner, default))!.Id;
        for (var i = 0; i < 128; i++)
        {
            File.WriteAllText(Path.Combine(_root, ".stage-foreign-" + i), "keep");
        }

        cache.Reconcile(Array.Empty<ExternalLogoOwner>(), default);
        Assert.NotNull(cache.GetById(id));
        Assert.True(logger.Warnings > 0);
    }

    [Fact]
    public async Task Reconcile_ReclaimsCapacityButNeverEvictsActiveLogo()
    {
        var firstOwner = new ExternalLogoOwner("source", "provider", 1, "a");
        var secondOwner = new ExternalLogoOwner("source", "provider", 2, "b");
        _handler.Bytes = Image(SKColors.Red);
        using var cache = new ExternalChannelLogoCache(_root, NullLogger<ExternalChannelLogoCache>.Instance, _handler, imageLimit: 1);
        cache.Reconcile(new[] { firstOwner, secondOwner }, default);
        var first = await cache.RefreshAsync("https://example.com/a", TimeSpan.Zero, null, firstOwner, default);
        _handler.Bytes = Image(SKColors.Blue);
        Assert.Null(await cache.RefreshAsync("https://example.com/b", TimeSpan.Zero, null, secondOwner, default));
        Assert.NotNull(cache.GetById(first!.Id));
        cache.Reconcile(new[] { secondOwner }, default);
        Assert.Null(cache.GetById(first.Id));
        // The failed URL's retry backoff is independent of reconciliation.
        Assert.NotNull(await cache.RefreshAsync("https://example.com/c", TimeSpan.Zero, null, secondOwner, default));
    }

    [Fact]
    public async Task Reconcile_UntrustedOwnerIdentifiersCannotEscapeCache()
    {
        var owner = new ExternalLogoOwner("../../outside?secret", "../provider", 42, "../../channel?secret");
        _handler.Bytes = Image(SKColors.Red);
        using var cache = Create();
        cache.Reconcile(new[] { owner }, default);
        var id = (await cache.RefreshAsync("https://example.com/a?secret", TimeSpan.Zero, null, owner, default))!.Id;
        Assert.NotNull(cache.GetById(id));
        Assert.DoesNotContain("secret", File.ReadAllText(Path.Combine(_root, "ownership.json")));
        cache.Reconcile(Array.Empty<ExternalLogoOwner>(), default);
        Assert.Null(cache.GetById(id));
    }

    [Fact]
    public async Task Reconcile_PreservesStagingSymlinkAndOutsideTarget()
    {
        var outside = Path.Combine(AppContext.BaseDirectory, "logo-foreign-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(outside, "keep");
        try
        {
            using var cache = Create();
            cache.Reconcile(Array.Empty<ExternalLogoOwner>(), default);
            var link = Path.Combine(_root, "images", ".stage-" + Guid.NewGuid().ToString("N"));
            File.CreateSymbolicLink(link, outside);

            cache.Reconcile(Array.Empty<ExternalLogoOwner>(), default);

            Assert.NotNull(new FileInfo(link).LinkTarget);
            Assert.Equal("keep", File.ReadAllText(outside));
        }
        finally
        {
            File.Delete(outside);
        }
    }

    [Fact]
    public void Reconcile_PreservesUnprovenDigestNamedImage()
    {
        var bytes = Image(SKColors.Red);
        var id = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var directory = Path.Combine(_root, "images");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, id + ".img");
        File.WriteAllBytes(path, bytes);
        using var cache = Create();

        cache.Reconcile(Array.Empty<ExternalLogoOwner>(), default);

        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Reconcile_PreservesReplacedUrlRecordAndItsReferencedImage()
    {
        var firstOwner = new ExternalLogoOwner("source", "provider", 1, "first");
        var secondOwner = new ExternalLogoOwner("source", "provider", 2, "second");
        _handler.Bytes = Image(SKColors.Red);
        using var cache = Create();
        cache.Reconcile(new[] { firstOwner, secondOwner }, default);
        var first = await cache.RefreshAsync("https://example.com/first", TimeSpan.Zero, null, firstOwner, default);
        _handler.Bytes = Image(SKColors.Blue);
        await cache.RefreshAsync("https://example.com/second", TimeSpan.Zero, null, secondOwner, default);
        var urls = Path.Combine(_root, "urls");
        var firstKey = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("https://example.com/first")));
        var secondKey = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("https://example.com/second")));
        var secondPath = Path.Combine(urls, secondKey + ".url");
        var foreign = File.ReadAllBytes(Path.Combine(urls, firstKey + ".url"));
        File.WriteAllBytes(secondPath, foreign);

        cache.Reconcile(Array.Empty<ExternalLogoOwner>(), default);

        Assert.Equal(foreign, File.ReadAllBytes(secondPath));
        Assert.NotNull(cache.GetById(first!.Id));
    }

    [Fact]
    public async Task Refresh_InvalidOwnerIsNonFatal()
    {
        var owner = new ExternalLogoOwner("source", "provider", 1, new string('x', 8193));
        using var cache = Create();
        cache.Reconcile(new[] { owner }, default);
        Assert.Null(await cache.RefreshAsync("https://example.com/a", TimeSpan.Zero, null, owner, default));
        Assert.Equal(0, _handler.Requests);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private ExternalChannelLogoCache Create() => new(_root, NullLogger<ExternalChannelLogoCache>.Instance, _handler);

    private static byte[] Image(SKColor color)
    {
        using var bitmap = new SKBitmap(2, 2);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public byte[] Bytes { get; set; } = Array.Empty<byte>();

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public Uri? Location { get; set; }

        public int Requests { get; private set; }

        public Func<CancellationToken, Task>? Wait { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (Wait != null)
            {
                await Wait(cancellationToken);
            }

            var response = new HttpResponseMessage(Status) { Content = new ByteArrayContent(Bytes) };
            response.Headers.Location = Location;
            return response;
        }

        protected override void Dispose(bool disposing)
        {
            // Multiple cache instances in the restart test share this synthetic handler.
        }
    }

    private sealed class RecordingLogger : Microsoft.Extensions.Logging.ILogger<ExternalChannelLogoCache>
    {
        public int Warnings { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                Warnings++;
            }
        }
    }
}
