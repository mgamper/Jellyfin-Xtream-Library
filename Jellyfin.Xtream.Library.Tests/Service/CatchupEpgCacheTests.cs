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
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service;
using Jellyfin.Xtream.Library.Tests.Helpers;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

[Collection("PluginSingletonTests")]
public sealed class CatchupEpgCacheTests : IDisposable
{
    private readonly string _tempPath = Path.Combine(Path.GetTempPath(), "catchup-epg-cache-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<IXtreamClient> _client = new();
    private readonly MutableTimeProvider _timeProvider = new();
    private readonly PluginConfiguration _config;
    private readonly CatchupEpgCache _cache;

    public CatchupEpgCacheTests()
    {
        var appPaths = new Mock<IApplicationPaths>();
        appPaths.Setup(p => p.PluginConfigurationsPath).Returns(_tempPath);
        appPaths.Setup(p => p.DataPath).Returns(_tempPath);
        appPaths.Setup(p => p.ProgramDataPath).Returns(_tempPath);
        appPaths.Setup(p => p.CachePath).Returns(_tempPath);
        appPaths.Setup(p => p.LogDirectoryPath).Returns(_tempPath);
        appPaths.Setup(p => p.ConfigurationDirectoryPath).Returns(_tempPath);
        appPaths.Setup(p => p.TempDirectory).Returns(_tempPath);
        appPaths.Setup(p => p.PluginsPath).Returns(_tempPath);
        appPaths.Setup(p => p.WebPath).Returns(_tempPath);
        appPaths.Setup(p => p.ProgramSystemPath).Returns(_tempPath);
        var xmlSerializer = new Mock<IXmlSerializer>();
        xmlSerializer
            .Setup(s => s.DeserializeFromFile(It.IsAny<Type>(), It.IsAny<string>()))
            .Returns(new PluginConfiguration());
        _ = new Plugin(appPaths.Object, xmlSerializer.Object);

        _config = Plugin.Instance.Configuration;
        _config.Providers.Add(TestDataBuilder.CreateProviderConfig(
            baseUrl: "https://provider-a.example.test",
            username: "user-a",
            password: "pass-a"));
        _config.Providers.Add(TestDataBuilder.CreateProviderConfig(
            baseUrl: "https://provider-b.example.test",
            username: "user-b",
            password: "pass-b"));

        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, int _, CancellationToken _) => Guide(connection.BaseUrl));
        _client
            .Setup(c => c.GetUserAndServerInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, CancellationToken _) => new PlayerApi
            {
                ServerInfo = new ServerInfo
                {
                    Timezone = connection.BaseUrl switch
                    {
                        "https://provider-a.example.test" => "UTC",
                        "https://provider-b.example.test" => "Europe/Amsterdam",
                        "https://provider-c.example.test" => "Asia/Tokyo",
                        _ => "UTC",
                    },
                },
            });
        _cache = new CatchupEpgCache(_client.Object, NullLogger<CatchupEpgCache>.Instance, _timeProvider);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempPath))
        {
            Directory.Delete(_tempPath, recursive: true);
        }
    }

    [Fact]
    public async Task ProgrammeSuccessIsCachedWhenWaiterCancellationWins()
    {
        var providerKey = ProviderKey(0);
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var providerReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 100, It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo _, int _, CancellationToken token) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
                var result = Guide("published-before-cancellation");
                providerReturned.TrySetResult();
                return result;
            });

        var cancelled = _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        release.SetResult();
        await providerReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Yield();
        await Task.Yield();
        cts.Cancel();

        await cancelled;

        var cached = await _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);

        cached.Single().Title.Should().Be("published-before-cancellation");
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 100, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task PostInvalidateProgrammeRequestStartsFreshFlightImmediately()
    {
        var providerKey = ProviderKey(0);
        var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 100, It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo _, int _, CancellationToken token) =>
            {
                var attempt = Interlocked.Increment(ref attempts);
                if (attempt == 1)
                {
                    oldStarted.TrySetResult();
                    await oldRelease.Task.WaitAsync(token);
                    return Guide("old");
                }
                return Guide("fresh");
            });

        var oldRequest = _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);
        await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _cache.Invalidate();

        var fresh = await _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);

        fresh.Single().Title.Should().Be("fresh");
        attempts.Should().Be(2);

        oldRelease.SetResult();
        await FluentActions.Awaiting(() => oldRequest)
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ConcurrentSameKeyProgrammeRequestsShareOneProviderCall()
    {
        var providerKey = ProviderKey(0);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 100, It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo _, int _, CancellationToken _) =>
            {
                started.TrySetResult();
                await release.Task;
                return Guide("coalesced");
            });

        var first = _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);
        release.SetResult();

        await Task.WhenAll(first, second);

        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 100, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ConcurrentDifferentProvidersAndStreamsRemainIndependent()
    {
        var providerA = ProviderKey(0);
        var providerB = ProviderKey(1);

        await Task.WhenAll(
            _cache.GetProgrammesAsync(0, providerA, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None),
            _cache.GetProgrammesAsync(1, providerB, Plugin.Instance.GetCreds(1), 100, 5, CancellationToken.None),
            _cache.GetProgrammesAsync(0, providerA, Plugin.Instance.GetCreds(0), 101, 5, CancellationToken.None));

        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 100, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 101, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task LastWaiterCancellationCancelsUnderlyingProgrammeRequest()
    {
        var providerKey = ProviderKey(0);
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 100, It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo _, int _, CancellationToken token) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return Guide("unexpected");
            });

        var request = _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await FluentActions.Awaiting(() => request)
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task OneWaiterCancellationDoesNotCancelRemainingProgrammeWaiter()
    {
        var providerKey = ProviderKey(0);
        using var firstCts = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 100, It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo _, int _, CancellationToken _) =>
            {
                started.TrySetResult();
                await release.Task;
                return Guide("shared");
            });

        var cancelled = _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, firstCts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var remaining = _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);

        firstCts.Cancel();
        try
        {
            await cancelled;
        }
        catch (OperationCanceledException)
        {
        }

        release.SetResult();
        (await remaining).Single().Title.Should().Be("shared");
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 100, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task FailedProgrammeRequestIsNotCachedAsSuccess()
    {
        var providerKey = ProviderKey(0);
        var attempts = 0;
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 100, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                attempts++;
                return attempts == 1 ? null : Guide("retry");
            });

        await _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);
        await _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);

        attempts.Should().Be(2);
    }

    [Fact]
    public async Task SameProviderAndStreamReuseFreshProgrammeEntry()
    {
        var providerKey = ProviderKey(0);

        var first = await _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);
        var second = await _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);

        first.Single().Title.Should().Be("https://provider-a.example.test");
        second.Should().BeSameAs(first);
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == "https://provider-a.example.test"), 100, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ProvidersSharingStreamIdKeepSeparateProgrammeEntries()
    {
        var providerA = ProviderKey(0);
        var providerB = ProviderKey(1);

        var guideA = await _cache.GetProgrammesAsync(0, providerA, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);
        var guideB = await _cache.GetProgrammesAsync(1, providerB, Plugin.Instance.GetCreds(1), 100, 5, CancellationToken.None);
        var cachedA = await _cache.GetProgrammesAsync(0, providerA, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);
        var cachedB = await _cache.GetProgrammesAsync(1, providerB, Plugin.Instance.GetCreds(1), 100, 5, CancellationToken.None);

        guideA.Single().Title.Should().Be("https://provider-a.example.test");
        guideB.Single().Title.Should().Be("https://provider-b.example.test");
        cachedA.Should().BeSameAs(guideA);
        cachedB.Should().BeSameAs(guideB);
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 100, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task ClockSuccessIsCachedWhenWaiterCancellationWins()
    {
        var providerKey = ProviderKey(0);
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var providerReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client
            .Setup(c => c.GetUserAndServerInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo _, CancellationToken token) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
                var result = new PlayerApi { ServerInfo = new ServerInfo { Timezone = "UTC" } };
                providerReturned.TrySetResult();
                return result;
            });

        var cancelled = _cache.GetClockAsync(0, providerKey, Plugin.Instance.GetCreds(0), DateTimeOffset.UtcNow, 0, cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        release.SetResult();
        await providerReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Yield();
        cts.Cancel();

        try
        {
            await cancelled;
        }
        catch (OperationCanceledException)
        {
        }

        await _cache.GetClockAsync(0, providerKey, Plugin.Instance.GetCreds(0), DateTimeOffset.UtcNow, 0, CancellationToken.None);

        _client.Verify(
            c => c.GetUserAndServerInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task InvalidatedFlightCannotPublishStaleProgrammeResult()
    {
        var providerKey = ProviderKey(0);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 100, It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo _, int _, CancellationToken _) =>
            {
                started.TrySetResult();
                await release.Task;
                return Guide("stale");
            });

        var oldRequest = _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _cache.Invalidate();
        release.SetResult();

        await FluentActions.Awaiting(() => oldRequest)
            .Should().ThrowAsync<OperationCanceledException>();

        var fresh = await _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);
        fresh.Single().Title.Should().Be("stale");
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 100, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task PostInvalidateClockRequestStartsFreshFlightImmediately()
    {
        var providerKey = ProviderKey(0);
        var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        _client
            .Setup(c => c.GetUserAndServerInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo _, CancellationToken token) =>
            {
                var attempt = Interlocked.Increment(ref attempts);
                if (attempt == 1)
                {
                    oldStarted.TrySetResult();
                    await oldRelease.Task.WaitAsync(token);
                }
                return new PlayerApi { ServerInfo = new ServerInfo { Timezone = "UTC" } };
            });

        var oldRequest = _cache.GetClockAsync(0, providerKey, Plugin.Instance.GetCreds(0), DateTimeOffset.UtcNow, 0, CancellationToken.None);
        await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _cache.Invalidate();

        await _cache.GetClockAsync(0, providerKey, Plugin.Instance.GetCreds(0), DateTimeOffset.UtcNow, 0, CancellationToken.None);

        attempts.Should().Be(2);
        oldRelease.SetResult();
        await FluentActions.Awaiting(() => oldRequest)
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ConcurrentClockColdMissesShareOneProviderCall()
    {
        var providerKey = ProviderKey(0);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client
            .Setup(c => c.GetUserAndServerInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo _, CancellationToken _) =>
            {
                started.TrySetResult();
                await release.Task;
                return new PlayerApi { ServerInfo = new ServerInfo { Timezone = "UTC" } };
            });

        var first = _cache.GetClockAsync(0, providerKey, Plugin.Instance.GetCreds(0), DateTimeOffset.UtcNow, 0, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = _cache.GetClockAsync(0, providerKey, Plugin.Instance.GetCreds(0), DateTimeOffset.UtcNow, 0, CancellationToken.None);
        release.SetResult();

        await Task.WhenAll(first, second);

        _client.Verify(
            c => c.GetUserAndServerInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ReorderingProvidersDoesNotReuseAnotherProvidersProgrammeEntry()
    {
        var providerA = ProviderKey(0);
        var guideA = await _cache.GetProgrammesAsync(0, providerA, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);

        (_config.Providers[0], _config.Providers[1]) = (_config.Providers[1], _config.Providers[0]);
        var providerBNowAtZero = ProviderKey(0);
        var providerANowAtOne = ProviderKey(1);

        var guideB = await _cache.GetProgrammesAsync(0, providerBNowAtZero, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);
        var cachedA = await _cache.GetProgrammesAsync(1, providerANowAtOne, Plugin.Instance.GetCreds(1), 100, 5, CancellationToken.None);
        var cachedB = await _cache.GetProgrammesAsync(0, providerBNowAtZero, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);

        guideA.Single().Title.Should().Be("https://provider-a.example.test");
        guideB.Single().Title.Should().Be("https://provider-b.example.test");
        cachedA.Should().BeSameAs(guideA);
        cachedB.Should().BeSameAs(guideB);
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == "https://provider-a.example.test"), 100, It.IsAny<CancellationToken>()),
            Times.Once);
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == "https://provider-b.example.test"), 100, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ReplacingProviderAtSameIndexRequestsUsingReplacementCredentials()
    {
        var providerA = ProviderKey(0);
        await _cache.GetProgrammesAsync(0, providerA, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);

        _config.Providers[0] = TestDataBuilder.CreateProviderConfig(
            baseUrl: "https://provider-c.example.test",
            username: "user-c",
            password: "pass-c");
        var providerC = ProviderKey(0);

        var replacementGuide = await _cache.GetProgrammesAsync(0, providerC, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);
        var cachedReplacement = await _cache.GetProgrammesAsync(0, providerC, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);

        replacementGuide.Single().Title.Should().Be("https://provider-c.example.test");
        cachedReplacement.Should().BeSameAs(replacementGuide);
        _client.Verify(
            c => c.GetSimpleDataTableAsync(
                It.Is<ConnectionInfo>(connection =>
                    connection.BaseUrl == "https://provider-c.example.test"
                    && connection.UserName == "user-c"
                    && connection.Password == "pass-c"),
                100,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ExpiredEntryIsRefetchedAndRefreshedForTheSameProvider()
    {
        var providerKey = ProviderKey(0);
        var sequence = new Queue<EpgListings>(new[]
        {
            Guide("first"),
            Guide("refreshed"),
        });
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 100, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => sequence.Dequeue());

        var initial = await _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 1, CancellationToken.None);
        var cached = await _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 1, CancellationToken.None);
        _timeProvider.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromTicks(1));
        var refreshed = await _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 1, CancellationToken.None);
        var refreshedHit = await _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 1, CancellationToken.None);

        initial.Single().Title.Should().Be("first");
        cached.Should().BeSameAs(initial);
        refreshed.Single().Title.Should().Be("refreshed");
        refreshedHit.Should().BeSameAs(refreshed);
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 100, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task ProgrammeCacheStillEvictsOldestEntryAtCapacity()
    {
        var providerKey = ProviderKey(0);

        for (var streamId = 1; streamId <= CatchupEpgCache.MaxEntries + 1; streamId++)
        {
            await _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), streamId, 5, CancellationToken.None);
            _timeProvider.Advance(TimeSpan.FromSeconds(1));
        }

        await _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 1, 5, CancellationToken.None);

        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Exactly(CatchupEpgCache.MaxEntries + 2));
    }

    [Fact]
    public async Task CallerCancellationDoesNotCacheEmptyGuideAndNextRequestCanSucceed()
    {
        var providerKey = ProviderKey(0);
        using var cts = new CancellationTokenSource();
        var requestStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 100, It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo _, int _, CancellationToken token) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    requestStarted.TrySetResult(true);
                    await Task.Delay(Timeout.Infinite, token);
                    return null;
                }

                return Guide("recovered");
            });

        var cancelledRequest = _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, cts.Token);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        await FluentActions.Awaiting(() => cancelledRequest)
            .Should().ThrowAsync<OperationCanceledException>();

        var recovered = await _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);
        var cached = await _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);

        recovered.Single().Title.Should().Be("recovered");
        cached.Should().BeSameAs(recovered);
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 100, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task TransportFailureIsNotCachedAsSuccess()
    {
        var providerKey = ProviderKey(0);
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 100, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("transport went away"));

        var result = await _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);
        var cached = await _cache.GetProgrammesAsync(0, providerKey, Plugin.Instance.GetCreds(0), 100, 5, CancellationToken.None);

        result.Should().BeEmpty();
        cached.Should().BeEmpty();
        cached.Should().NotBeSameAs(result);
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 100, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task ProviderClockEntriesRemainProviderQualifiedAcrossReorderAndShiftChanges()
    {
        var atUtc = new DateTimeOffset(2026, 7, 14, 20, 0, 0, TimeSpan.Zero);
        var providerA = ProviderKey(0);
        var providerB = ProviderKey(1);

        var clockA = await _cache.GetClockAsync(0, providerA, Plugin.Instance.GetCreds(0), atUtc, 0, CancellationToken.None);
        var clockB = await _cache.GetClockAsync(1, providerB, Plugin.Instance.GetCreds(1), atUtc, 0, CancellationToken.None);
        var clockAHit = await _cache.GetClockAsync(0, providerA, Plugin.Instance.GetCreds(0), atUtc, 0, CancellationToken.None);
        var clockBHit = await _cache.GetClockAsync(1, providerB, Plugin.Instance.GetCreds(1), atUtc, 0, CancellationToken.None);

        (_config.Providers[0], _config.Providers[1]) = (_config.Providers[1], _config.Providers[0]);
        var providerBNowAtZero = ProviderKey(0);
        var providerANowAtOne = ProviderKey(1);
        var reorderedB = await _cache.GetClockAsync(0, providerBNowAtZero, Plugin.Instance.GetCreds(0), atUtc, 0, CancellationToken.None);
        var reorderedA = await _cache.GetClockAsync(1, providerANowAtOne, Plugin.Instance.GetCreds(1), atUtc, 0, CancellationToken.None);

        var shiftedA = await _cache.GetClockAsync(1, providerANowAtOne, Plugin.Instance.GetCreds(1), atUtc, 60, CancellationToken.None);
        var shiftedAHit = await _cache.GetClockAsync(1, providerANowAtOne, Plugin.Instance.GetCreds(1), atUtc, 60, CancellationToken.None);

        _config.Providers[1] = TestDataBuilder.CreateProviderConfig(
            baseUrl: "https://provider-c.example.test",
            username: "user-c",
            password: "pass-c");
        var providerC = ProviderKey(1);
        var replacementClock = await _cache.GetClockAsync(1, providerC, Plugin.Instance.GetCreds(1), atUtc, 0, CancellationToken.None);

        clockA.Offset.Should().Be(TimeSpan.Zero);
        clockB.Offset.Should().Be(TimeSpan.FromHours(2));
        clockAHit.Offset.Should().Be(clockA.Offset);
        clockBHit.Offset.Should().Be(clockB.Offset);
        reorderedB.Offset.Should().Be(clockB.Offset);
        reorderedA.Offset.Should().Be(clockA.Offset);
        shiftedA.Offset.Should().Be(TimeSpan.FromHours(1));
        shiftedAHit.Offset.Should().Be(shiftedA.Offset);
        replacementClock.Offset.Should().Be(TimeSpan.FromHours(9));
        _client.Verify(c => c.GetUserAndServerInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(4));
    }

    private string ProviderKey(int providerIndex)
        => LiveTvService.BuildCatchupProviderIdentities(_config)[providerIndex];

    private static EpgListings Guide(string title)
        => new()
        {
            Listings = new List<EpgProgram>
            {
                new() { Title = title, StartTimestamp = 1, StopTimestamp = 2 },
            },
        };

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow = new(2026, 7, 14, 20, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan amount) => _utcNow += amount;
    }
}
