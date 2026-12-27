// Copyright (C) 2024  Roland Breitschaft
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System.Globalization;
using System.Net;
using System.Net.Http;
using FluentAssertions;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service;
using Jellyfin.Xtream.Library.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public sealed class ProviderEpgCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "provider-epg-test-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<IXtreamClient> _client = new();
    private readonly DateTime _initial = DateTime.UtcNow.AddMinutes(1);
    private readonly TimeSpan _interval = TimeSpan.FromHours(24);
    private DateTime _now;

    public ProviderEpgCacheTests()
    {
        _now = _initial;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task XmltvCacheSurvivesRestartAndRefreshesAtThe24HourBoundary()
    {
        var connection = Connection();
        var first = Feed("First");
        var second = Feed("Second");
        _client.SetupSequence(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(first).ReturnsAsync(second);

        using (var cache = CreateCache())
        {
            (await cache.GetXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().Be(first);
            _now = _initial.AddHours(24).AddTicks(-1);
            (await cache.GetXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().Be(first);
        }

        using var restarted = CreateCache();
        (await restarted.GetXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().Be(first);
        _now = _initial.AddHours(24);
        (await restarted.GetXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().Be(second);
        _client.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task FutureXmltvTimestampsRefreshOnceAndFailedRefreshRemainsThrottled()
    {
        var connection = Connection();
        var previous = Feed("First");
        _client.SetupSequence(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(previous)
            .ReturnsAsync((string?)null);
        using var cache = CreateCache();

        (await cache.GetXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().Be(previous);
        _now = _initial.AddHours(-2);
        (await cache.GetXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().Be(previous);
        (await cache.GetXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().Be(previous);
        _client.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task FutureFallbackTimestampsRefreshOnceAndFailedRefreshRemainsThrottled()
    {
        var connection = Connection();
        var previous = new EpgListings
        {
            Listings = [new EpgProgram { Title = "First", StartTimestamp = 1, StopTimestamp = 2 }],
        };
        _client.SetupSequence(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(previous)
            .ReturnsAsync((EpgListings?)null);
        using var cache = CreateCache();

        (await cache.GetFallbackAsync(connection, 42, _interval, false, CancellationToken.None))!.Listings[0].Title.Should().Be("First");
        _now = _initial.AddHours(-2);
        (await cache.GetFallbackAsync(connection, 42, _interval, false, CancellationToken.None))!.Listings[0].Title.Should().Be("First");
        (await cache.GetFallbackAsync(connection, 42, _interval, false, CancellationToken.None))!.Listings[0].Title.Should().Be("First");
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task XmltvReplacementAtQuotaPreservesOtherProviderAndSurvivesRestart(bool byteQuota, bool finalFits)
    {
        var first = Connection();
        var other = Connection("http://other.invalid", "other", "other-password");
        var oldFeed = Feed("First");
        var newFeed = Feed("A substantially longer replacement title");
        var otherFeed = Feed("Other");
        _client.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, CancellationToken _) =>
                connection.BaseUrl == other.BaseUrl ? otherFeed : oldFeed);

        using (var cache = CreateCache())
        {
            (await cache.ReadXmltvAsync(first, _interval, false, CancellationToken.None)).Should().Be(oldFeed);
            (await cache.ReadXmltvAsync(other, _interval, false, CancellationToken.None)).Should().Be(otherFeed);
            var directory = Path.Combine(_root, "xmltv");
            if (byteQuota)
            {
                var existing = Directory.GetFiles(directory, "*.xmltv").Sum(path => new FileInfo(path).Length);
                var finalBytes = 512L * 1024 * 1024 - existing - (newFeed.Length - oldFeed.Length) + (finalFits ? 0 : 1);
                CreateQuotaFile(directory, 1, 256L * 1024 * 1024);
                CreateQuotaFile(directory, 2, finalBytes - (256L * 1024 * 1024));
            }
            else
            {
                for (var i = 1; i <= 126; i++)
                {
                    CreateQuotaFile(directory, i, 1);
                }
            }

            _client.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ConnectionInfo connection, CancellationToken _) =>
                    connection.BaseUrl == other.BaseUrl ? otherFeed : newFeed);
            (await cache.ReadXmltvAsync(first, _interval, true, CancellationToken.None)).Should().Be(finalFits ? newFeed : oldFeed);
            (await cache.ReadXmltvAsync(other, _interval, false, CancellationToken.None)).Should().Be(otherFeed);
        }

        using var restarted = CreateCache();
        (await restarted.ReadXmltvAsync(first, _interval, false, CancellationToken.None)).Should().Be(finalFits ? newFeed : oldFeed);
        (await restarted.ReadXmltvAsync(other, _interval, false, CancellationToken.None)).Should().Be(otherFeed);
    }

    [Fact]
    public async Task InitialTitlelessXmltvIsRejectedAcrossRestartUntilExplicitRetrySucceeds()
    {
        var connection = Connection();
        var invalid = Feed("First").Replace("<title>First</title>", "<title>  </title>", StringComparison.Ordinal);
        var valid = Feed("Valid");
        _client.SetupSequence(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(invalid).ReturnsAsync(valid);

        using (var cache = CreateCache())
        {
            (await cache.RefreshXmltvIfDueAsync(connection, _interval, CancellationToken.None)).Should().BeFalse();
            (await cache.ReadXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().BeNull();
        }

        Directory.GetFiles(_root, "*.xmltv", SearchOption.AllDirectories).Should().BeEmpty();
        using var restarted = CreateCache();
        (await restarted.RefreshXmltvIfDueAsync(connection, _interval, CancellationToken.None)).Should().BeFalse();
        (await restarted.ReadXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().BeNull();
        _client.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);

        (await restarted.ReadXmltvAsync(connection, _interval, true, CancellationToken.None)).Should().Be(valid);
        (await restarted.RefreshXmltvIfDueAsync(connection, _interval, CancellationToken.None)).Should().BeTrue();
        _client.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task InitialPartiallyValidXmltvIsAcceptedWithoutLosingUsableProgrammes()
    {
        var connection = Connection();
        var valid = Feed("Valid");
        var mixed = valid.Replace("</tv>", Feed("Invalid").Replace("<title>Invalid</title>", string.Empty, StringComparison.Ordinal)
            .Replace("<tv>", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        _client.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync(mixed);

        using (var cache = CreateCache())
        {
            (await cache.RefreshXmltvIfDueAsync(connection, _interval, CancellationToken.None)).Should().BeTrue();
        }

        using var restarted = CreateCache();
        (await restarted.ReadXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().Contain("<title>Valid</title>");
        _client.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task InvalidReplacementDoesNotChangeLastSuccessfulTimestamp()
    {
        var connection = Connection();
        var first = Feed("Valid");
        var invalid = first.Replace("<title>Valid</title>", string.Empty, StringComparison.Ordinal);
        _client.SetupSequence(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(first).ReturnsAsync(invalid);
        using var cache = CreateCache();

        (await cache.RefreshXmltvIfDueAsync(connection, _interval, CancellationToken.None)).Should().BeTrue();
        var path = Directory.GetFiles(_root, "*.xmltv", SearchOption.AllDirectories).Single();
        var successfulTime = File.GetLastWriteTimeUtc(path);
        _now = _initial.AddHours(1);
        (await cache.ReadXmltvAsync(connection, _interval, true, CancellationToken.None)).Should().Be(first);
        File.GetLastWriteTimeUtc(path).Should().Be(successfulTime);
        (await cache.ReadXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().Be(first);
        _client.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task GuideReadUsesStaleDataUntilScheduledRefresh()
    {
        var connection = Connection();
        _client.SetupSequence(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Feed("First")).ReturnsAsync(Feed("Second"));
        using var cache = CreateCache();

        (await cache.ReadXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().Contain("First");
        _now = _initial.AddHours(25);
        (await cache.ReadXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().Contain("First");
        _client.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        (await cache.RefreshXmltvIfDueAsync(connection, _interval, CancellationToken.None)).Should().BeTrue();
        (await cache.ReadXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().Contain("Second");
        _client.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task FailedScheduledRefreshReportsFailureAndKeepsLastGood()
    {
        var connection = Connection();
        var first = Feed("First");
        _client.SetupSequence(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(first).ThrowsAsync(new HttpRequestException("Synthetic failure", null, HttpStatusCode.Forbidden));
        using var cache = CreateCache();
        await cache.ReadXmltvAsync(connection, _interval, false, CancellationToken.None);
        _now = _initial.AddHours(25);

        (await cache.RefreshXmltvIfDueAsync(connection, _interval, CancellationToken.None)).Should().BeFalse();
        (await cache.RefreshXmltvIfDueAsync(connection, _interval, CancellationToken.None)).Should().BeFalse();
        (await cache.ReadXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().Be(first);
        _client.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ConcurrentScheduledRefreshesShareOneProviderRequest()
    {
        var connection = Connection();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo _, CancellationToken token) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
                return Feed("First");
            });
        using var cache = CreateCache();

        var first = cache.RefreshXmltvIfDueAsync(connection, _interval, CancellationToken.None);
        await started.Task;
        var second = cache.RefreshXmltvIfDueAsync(connection, _interval, CancellationToken.None);
        release.SetResult();
        (await first).Should().BeTrue();
        (await second).Should().BeTrue();
        _client.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ConcurrentForcedRefreshesShareTheSameAttempt()
    {
        var connection = Connection();
        _client.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Feed("First"));
        using var cache = CreateCache();
        await cache.ReadXmltvAsync(connection, _interval, false, CancellationToken.None);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo _, CancellationToken token) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
                return Feed("Second");
            });

        var first = cache.ReadXmltvAsync(connection, _interval, true, CancellationToken.None);
        await started.Task;
        var second = cache.ReadXmltvAsync(connection, _interval, true, CancellationToken.None);
        release.SetResult();
        (await first).Should().Contain("Second");
        (await second).Should().Contain("Second");
        _client.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ExplicitRefreshBypassesTheInterval()
    {
        var connection = Connection();
        _client.SetupSequence(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Feed("First")).ReturnsAsync(Feed("Second"));
        using var cache = CreateCache();

        (await cache.GetXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().Contain("First");
        (await cache.GetXmltvAsync(connection, _interval, true, CancellationToken.None)).Should().Contain("Second");
        _client.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task SyntacticallyCompleteResponseWithAnInternalGapDoesNotReplaceLastGood()
    {
        var start = _initial.AddHours(-1).ToString("yyyyMMddHHmmss +0000", CultureInfo.InvariantCulture);
        var middle = _initial.AddHours(1).ToString("yyyyMMddHHmmss +0000", CultureInfo.InvariantCulture);
        var gapEnd = _initial.AddHours(2).ToString("yyyyMMddHHmmss +0000", CultureInfo.InvariantCulture);
        var stop = _initial.AddHours(3).ToString("yyyyMMddHHmmss +0000", CultureInfo.InvariantCulture);
        var first = $"<tv><programme channel=\"a\" start=\"{start}\" stop=\"{stop}\"><title>First</title></programme></tv>";
        var incomplete = $"<tv><programme channel=\"a\" start=\"{start}\" stop=\"{middle}\"/><programme channel=\"a\" start=\"{gapEnd}\" stop=\"{stop}\"/></tv>";
        _client.SetupSequence(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(first).ReturnsAsync(incomplete);
        using var cache = CreateCache();
        var connection = Connection();

        (await cache.GetXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().Be(first);
        (await cache.GetXmltvAsync(connection, _interval, true, CancellationToken.None)).Should().Be(first);
    }

    [Theory]
    [InlineData("403")]
    [InlineData("429")]
    [InlineData("500")]
    [InlineData("timeout")]
    [InlineData("malformed")]
    [InlineData("empty")]
    [InlineData("incomplete")]
    [InlineData("missing-title")]
    public async Task FailedOrIncompleteRefreshKeepsLastGoodAcrossRestart(string failure)
    {
        var connection = Connection();
        var first = Feed("First", includeSecondChannel: true);
        _client.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync(first);
        using (var cache = CreateCache())
        {
            (await cache.GetXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().Be(first);
            _now = _initial.AddHours(24);
            var setup = _client.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()));
            if (int.TryParse(failure, out var status))
            {
                setup.ThrowsAsync(new HttpRequestException("Synthetic failure", null, (HttpStatusCode)status));
            }
            else if (failure == "timeout")
            {
                setup.ThrowsAsync(new TimeoutException("Synthetic timeout"));
            }
            else
            {
                setup.ReturnsAsync(failure switch
                {
                    "malformed" => "<tv><programme",
                    "empty" => "<tv></tv>",
                    "missing-title" => first.Replace("<title>First</title>", string.Empty, StringComparison.Ordinal),
                    _ => Feed("Incomplete"),
                });
            }

            (await cache.GetXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().Be(first);
        }

        using var restarted = CreateCache();
        (await restarted.GetXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().Be(first);
        _client.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task CancelledRefreshDoesNotReplaceLastGood()
    {
        var connection = Connection();
        var first = Feed("First");
        _client.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync(first);
        using (var cache = CreateCache())
        {
            await cache.GetXmltvAsync(connection, _interval, false, CancellationToken.None);
            _now = _initial.AddHours(24);
            using var cancellation = new CancellationTokenSource();
            _client.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
                .Returns(async (ConnectionInfo _, CancellationToken token) =>
                {
                    cancellation.Cancel();
                    await Task.Delay(Timeout.Infinite, token);
                    return first;
                });
            await FluentActions.Awaiting(() => cache.GetXmltvAsync(connection, _interval, false, cancellation.Token))
                .Should().ThrowAsync<OperationCanceledException>();
        }

        _now = _initial.AddHours(1);
        using var restarted = CreateCache();
        (await restarted.GetXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().Be(first);
    }

    [Fact]
    public async Task UnavailableXmltvIsNotRepeatedOnEveryGuideBuildOrRestart()
    {
        var connection = Connection();
        _client.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        using (var cache = CreateCache())
        {
            (await cache.GetXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().BeNull();
        }

        using var restarted = CreateCache();
        (await restarted.GetXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().BeNull();
        _client.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        _now = _initial.AddHours(24);
        (await restarted.GetXmltvAsync(connection, _interval, false, CancellationToken.None)).Should().BeNull();
        _client.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task CacheSeparatesProvidersAndChangedCredentials()
    {
        var first = Connection("http://first.invalid", "user-a", "pass-a");
        var second = Connection("http://second.invalid", "user-a", "pass-a");
        var changed = Connection("http://first.invalid", "user-a", "pass-b");
        _client.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, CancellationToken _) => Feed(connection.BaseUrl + connection.Password));
        using var cache = CreateCache();

        var firstResult = await cache.GetXmltvAsync(first, _interval, false, CancellationToken.None);
        var secondResult = await cache.GetXmltvAsync(second, _interval, false, CancellationToken.None);
        var changedResult = await cache.GetXmltvAsync(changed, _interval, false, CancellationToken.None);
        (await cache.GetXmltvAsync(first, _interval, false, CancellationToken.None)).Should().Be(firstResult);

        firstResult.Should().NotBe(secondResult).And.NotBe(changedResult);
        _client.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public async Task FullXmltvCacheDoesNotEvictAnotherProvidersLastGoodData()
    {
        var first = Connection();
        var second = Connection("http://second.invalid");
        var firstFeed = Feed("First");
        var secondFeed = Feed("Second");
        _client.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, CancellationToken _) => connection.BaseUrl == first.BaseUrl ? firstFeed : secondFeed);
        using var cache = CreateCache();

        (await cache.GetXmltvAsync(second, _interval, false, CancellationToken.None)).Should().Be(secondFeed);
        var directory = Path.Combine(_root, "xmltv");
        var secondPath = Directory.GetFiles(directory, "*.xmltv").Single();
        File.SetLastWriteTimeUtc(secondPath, DateTime.UtcNow.AddDays(-7));
        (await cache.GetXmltvAsync(first, _interval, false, CancellationToken.None)).Should().Be(firstFeed);

        for (int i = 0; i < 126; i++)
        {
            var name = i.ToString("x64", CultureInfo.InvariantCulture)
                + "_" + new string('b', 64) + "_" + new string('c', 64) + ".xmltv";
            await File.WriteAllTextAsync(Path.Combine(directory, name), "x");
        }

        var newer = Feed("New first");
        _client.Setup(c => c.GetXmltvAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == first.BaseUrl), It.IsAny<CancellationToken>()))
            .ReturnsAsync(newer);
        (await cache.GetXmltvAsync(first, _interval, true, CancellationToken.None)).Should().Be(newer);
        File.Exists(secondPath).Should().BeTrue();
        (await cache.GetXmltvAsync(second, _interval, false, CancellationToken.None)).Should().Be(secondFeed);
    }

    [Fact]
    public async Task JsonFallbackRetainsProgrammesAndDoesNotRetryFailuresAfterRestart()
    {
        var connection = Connection();
        var first = new EpgListings
        {
            Listings = new List<EpgProgram>
            {
                new() { Title = "First", StartTimestamp = new DateTimeOffset(_initial.AddHours(-1)).ToUnixTimeSeconds(), StopTimestamp = new DateTimeOffset(_initial.AddDays(3)).ToUnixTimeSeconds() },
            },
        };
        _client.SetupSequence(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(first).ReturnsAsync((EpgListings?)null);
        using (var cache = CreateCache())
        {
            (await cache.GetFallbackAsync(connection, 42, _interval, false, CancellationToken.None))!.Listings[0].Title.Should().Be("First");
            _now = _initial.AddHours(24);
            (await cache.GetFallbackAsync(connection, 42, _interval, false, CancellationToken.None))!.Listings[0].Title.Should().Be("First");
        }

        using var restarted = CreateCache();
        (await restarted.GetFallbackAsync(connection, 42, _interval, false, CancellationToken.None))!.Listings[0].Title.Should().Be("First");
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \t")]
    [InlineData("IAoJ")]
    [InlineData("AA==")]
    [InlineData("AQ==")]
    [InlineData("\0")]
    public async Task InitialJsonWithMeaninglessTitleIsRejectedAcrossRestart(string? title)
    {
        var program = new EpgProgram { StartTimestamp = 1, StopTimestamp = 2 };
        if (title != null)
        {
            program.Title = title;
        }

        _client.Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EpgListings { Listings = [program] });
        var connection = Connection();
        using (var cache = CreateCache())
        {
            var result = await cache.RefreshFallbackIfDueAsync(connection, 42, _interval, CancellationToken.None);
            result.Successful.Should().BeFalse();
            result.Listings.Should().BeNull();
        }

        var path = Directory.GetFiles(_root, "fallback-42.json", SearchOption.AllDirectories).Single();
        var persisted = JObject.Parse(await File.ReadAllTextAsync(path));
        persisted.Value<DateTime>("LastSuccessUtc").Should().Be(DateTime.MinValue);
        using var restarted = CreateCache();
        var afterRestart = await restarted.RefreshFallbackIfDueAsync(connection, 42, _interval, CancellationToken.None);
        afterRestart.Successful.Should().BeFalse();
        afterRestart.Listings.Should().BeNull();
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("Sendung \u00e9")]
    [InlineData("Show \ud83d\ude00")]
    public async Task JsonFallbackRetainsXmlSafeUnicodeAcrossRestart(string title)
    {
        _client.Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EpgListings { Listings = [new EpgProgram { Title = title, StartTimestamp = 1, StopTimestamp = 2 }] });
        var connection = Connection();
        using (var cache = CreateCache())
        {
            var result = await cache.RefreshFallbackIfDueAsync(connection, 42, _interval, CancellationToken.None);
            result.Successful.Should().BeTrue();
            result.Listings!.Listings.Should().ContainSingle().Which.Title.Should().Be(title);
        }

        using var restarted = CreateCache();
        var afterRestart = await restarted.ReadFallbackAsync(connection, 42, _interval, false, CancellationToken.None);
        afterRestart!.Listings.Should().ContainSingle().Which.Title.Should().Be(title);
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PartialJsonKeepsUsableProgrammesAndInvalidReplacementPreservesSuccessTime()
    {
        var start = new DateTimeOffset(_initial.AddHours(-1)).ToUnixTimeSeconds();
        var stop = new DateTimeOffset(_initial.AddHours(3)).ToUnixTimeSeconds();
        var valid = new EpgProgram { Title = "VmFsaWQgc2hvdw==", StartTimestamp = start, StopTimestamp = stop };
        var invalid = new EpgProgram { Title = "AA==", StartTimestamp = start, StopTimestamp = stop };
        _client.SetupSequence(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EpgListings { Listings = [invalid, valid] })
            .ReturnsAsync(new EpgListings { Listings = [invalid] });
        var connection = Connection();
        using (var cache = CreateCache())
        {
            var first = await cache.RefreshFallbackIfDueAsync(connection, 42, _interval, CancellationToken.None);
            first.Successful.Should().BeTrue();
            first.Listings!.Listings.Should().ContainSingle().Which.Title.Should().Be(valid.Title);
            var path = Directory.GetFiles(_root, "fallback-42.json", SearchOption.AllDirectories).Single();
            var originalSuccess = JObject.Parse(await File.ReadAllTextAsync(path)).Value<DateTime>("LastSuccessUtc");
            originalSuccess.Should().Be(_initial);

            _now = _initial.AddHours(25);
            var replacement = await cache.RefreshFallbackIfDueAsync(connection, 42, _interval, CancellationToken.None);
            replacement.Successful.Should().BeFalse();
            replacement.Listings!.Listings.Should().ContainSingle().Which.Title.Should().Be(valid.Title);
            JObject.Parse(await File.ReadAllTextAsync(path)).Value<DateTime>("LastSuccessUtc").Should().Be(originalSuccess);
        }

        using var restarted = CreateCache();
        (await restarted.ReadFallbackAsync(connection, 42, _interval, false, CancellationToken.None))!
            .Listings.Should().ContainSingle().Which.Title.Should().Be(valid.Title);
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData("IA==")]
    [InlineData("AA==")]
    public async Task LegacyTitlelessJsonCacheIsNotReportedAsSuccessfulOrRetriedImmediately(string title)
    {
        _client.Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EpgListings { Listings = [new EpgProgram { Title = "Valid title", StartTimestamp = 1, StopTimestamp = 2 }] });
        var connection = Connection();
        using (var cache = CreateCache())
        {
            (await cache.RefreshFallbackIfDueAsync(connection, 42, _interval, CancellationToken.None)).Successful.Should().BeTrue();
        }

        var path = Directory.GetFiles(_root, "fallback-42.json", SearchOption.AllDirectories).Single();
        var persisted = JObject.Parse(await File.ReadAllTextAsync(path));
        persisted["Listings"]!["epg_listings"]![0]!["title"] = title;
        await File.WriteAllTextAsync(path, persisted.ToString());
        using var restarted = CreateCache();
        var result = await restarted.RefreshFallbackIfDueAsync(connection, 42, _interval, CancellationToken.None);
        result.Successful.Should().BeFalse();
        result.Listings.Should().BeNull();
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()), Times.Once);
    }

    public static IEnumerable<object[]> JsonTimestampCases()
    {
        var maximum = DateTimeOffset.MaxValue.ToUnixTimeSeconds();
        yield return [1L, 2L, true];
        yield return [maximum - 1, maximum, true];
        yield return [DateTimeOffset.MinValue.ToUnixTimeSeconds() - 1, 2L, false];
        yield return [0L, 1L, false];
        yield return [maximum + 1, maximum + 2, false];
        yield return [1L, maximum + 1, false];
        yield return [2L, 2L, false];
        yield return [2L, 1L, false];
    }

    [Theory]
    [MemberData(nameof(JsonTimestampCases))]
    public async Task JsonFallbackTimestampAdmissionUsesXmltvDateRange(long start, long stop, bool expected)
    {
        _client.Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EpgListings
            {
                Listings = [new EpgProgram { Title = "Valid title", StartTimestamp = start, StopTimestamp = stop }],
            });
        using var cache = CreateCache();
        var result = await cache.RefreshFallbackIfDueAsync(Connection(), 42, _interval, CancellationToken.None);
        result.Successful.Should().Be(expected);
        (result.Listings != null).Should().Be(expected);
        var path = Directory.GetFiles(_root, "fallback-42.json", SearchOption.AllDirectories).Single();
        JObject.Parse(await File.ReadAllTextAsync(path)).Value<DateTime>("LastSuccessUtc")
            .Should().Be(expected ? _initial : DateTime.MinValue);
    }

    [Fact]
    public async Task InvalidJsonTimestampsPreservePartialResultsAndLastSuccessfulTime()
    {
        var start = new DateTimeOffset(_initial.AddHours(-1)).ToUnixTimeSeconds();
        var stop = new DateTimeOffset(_initial.AddHours(3)).ToUnixTimeSeconds();
        var maximum = DateTimeOffset.MaxValue.ToUnixTimeSeconds();
        var valid = new EpgProgram { Title = "Valid title", StartTimestamp = start, StopTimestamp = stop };
        var invalid = new EpgProgram { Title = "Invalid time", StartTimestamp = start, StopTimestamp = maximum + 1 };
        _client.SetupSequence(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EpgListings { Listings = [invalid, valid] })
            .ReturnsAsync(new EpgListings { Listings = [invalid] });
        var connection = Connection();
        using (var cache = CreateCache())
        {
            var first = await cache.RefreshFallbackIfDueAsync(connection, 42, _interval, CancellationToken.None);
            first.Successful.Should().BeTrue();
            first.Listings!.Listings.Should().ContainSingle().Which.Title.Should().Be(valid.Title);
            var path = Directory.GetFiles(_root, "fallback-42.json", SearchOption.AllDirectories).Single();
            var originalSuccess = JObject.Parse(await File.ReadAllTextAsync(path)).Value<DateTime>("LastSuccessUtc");
            originalSuccess.Should().Be(_initial);

            _now = _initial.AddHours(25);
            var replacement = await cache.RefreshFallbackIfDueAsync(connection, 42, _interval, CancellationToken.None);
            replacement.Successful.Should().BeFalse();
            replacement.Listings!.Listings.Should().ContainSingle().Which.Title.Should().Be(valid.Title);
            JObject.Parse(await File.ReadAllTextAsync(path)).Value<DateTime>("LastSuccessUtc").Should().Be(originalSuccess);
        }

        using var restarted = CreateCache();
        (await restarted.ReadFallbackAsync(connection, 42, _interval, false, CancellationToken.None))!
            .Listings.Should().ContainSingle().Which.Title.Should().Be(valid.Title);
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task LegacyOutOfRangeJsonTimestampIsRejectedAcrossRestartWithoutImmediateRetry()
    {
        _client.Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EpgListings { Listings = [new EpgProgram { Title = "Valid title", StartTimestamp = 1, StopTimestamp = 2 }] });
        var connection = Connection();
        using (var cache = CreateCache())
        {
            (await cache.RefreshFallbackIfDueAsync(connection, 42, _interval, CancellationToken.None)).Successful.Should().BeTrue();
        }

        var path = Directory.GetFiles(_root, "fallback-42.json", SearchOption.AllDirectories).Single();
        var persisted = JObject.Parse(await File.ReadAllTextAsync(path));
        persisted["Listings"]!["epg_listings"]![0]!["stop_timestamp"] = DateTimeOffset.MaxValue.ToUnixTimeSeconds() + 1;
        await File.WriteAllTextAsync(path, persisted.ToString());
        using var restarted = CreateCache();
        var result = await restarted.RefreshFallbackIfDueAsync(connection, 42, _interval, CancellationToken.None);
        result.Successful.Should().BeFalse();
        result.Listings.Should().BeNull();
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task InvalidJsonTimestampIsIsolatedFromOtherProvider()
    {
        var first = Connection();
        var second = Connection("http://second.invalid");
        var maximum = DateTimeOffset.MaxValue.ToUnixTimeSeconds();
        _client.Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, int _, CancellationToken _) => new EpgListings
            {
                Listings = [new EpgProgram { Title = "Valid title", StartTimestamp = 1, StopTimestamp = connection.BaseUrl == first.BaseUrl ? maximum + 1 : 2 }],
            });
        using var cache = CreateCache();
        (await cache.RefreshFallbackIfDueAsync(first, 42, _interval, CancellationToken.None)).Successful.Should().BeFalse();
        var valid = await cache.RefreshFallbackIfDueAsync(second, 42, _interval, CancellationToken.None);
        valid.Successful.Should().BeTrue();
        valid.Listings!.Listings.Should().ContainSingle().Which.StopTimestamp.Should().Be(2);
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task InvalidJsonFromOneProviderDoesNotAffectAnotherProvider()
    {
        var first = Connection();
        var second = Connection("http://second.invalid");
        _client.Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, int _, CancellationToken _) => new EpgListings
            {
                Listings = [new EpgProgram { Title = connection.BaseUrl == first.BaseUrl ? "IA==" : "Valid show", StartTimestamp = 1, StopTimestamp = 2 }],
            });
        using var cache = CreateCache();
        (await cache.RefreshFallbackIfDueAsync(first, 42, _interval, CancellationToken.None)).Successful.Should().BeFalse();
        var valid = await cache.RefreshFallbackIfDueAsync(second, 42, _interval, CancellationToken.None);
        valid.Successful.Should().BeTrue();
        valid.Listings!.Listings.Should().ContainSingle().Which.Title.Should().Be("Valid show");
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task JsonFallbackGuideReadsUseCachedDataUntilScheduledRefresh()
    {
        var connection = Connection();
        EpgListings Listings(string title) => new()
        {
            Listings = [new EpgProgram
            {
                Title = title,
                StartTimestamp = new DateTimeOffset(_initial.AddHours(-1)).ToUnixTimeSeconds(),
                StopTimestamp = new DateTimeOffset(_initial.AddDays(3)).ToUnixTimeSeconds(),
            }],
        };
        _client.SetupSequence(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Listings("First")).ReturnsAsync(Listings("Second"));
        using var cache = CreateCache();

        (await cache.ReadFallbackAsync(connection, 42, _interval, false, CancellationToken.None))!.Listings[0].Title.Should().Be("First");
        _now = _initial.AddHours(25);
        (await cache.ReadFallbackAsync(connection, 42, _interval, false, CancellationToken.None))!.Listings[0].Title.Should().Be("First");
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()), Times.Once);
        (await cache.GetFallbackAsync(connection, 42, _interval, false, CancellationToken.None))!.Listings[0].Title.Should().Be("Second");
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task JsonFallbackIsIsolatedByCredentialAndStream()
    {
        var first = Connection();
        var changed = Connection(password: "pass-b");
        _client.Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, int streamId, CancellationToken _) => new EpgListings
            {
                Listings = new List<EpgProgram>
                {
                    new() { Title = connection.Password + streamId, StartTimestamp = 1, StopTimestamp = 2 },
                },
            });
        using var cache = CreateCache();

        (await cache.GetFallbackAsync(first, 1, _interval, false, CancellationToken.None))!.Listings[0].Title.Should().Be("pass-a1");
        (await cache.GetFallbackAsync(first, 2, _interval, false, CancellationToken.None))!.Listings[0].Title.Should().Be("pass-a2");
        (await cache.GetFallbackAsync(changed, 1, _interval, false, CancellationToken.None))!.Listings[0].Title.Should().Be("pass-b1");
        (await cache.GetFallbackAsync(first, 1, _interval, false, CancellationToken.None))!.Listings[0].Title.Should().Be("pass-a1");
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    private ProviderEpgCache CreateCache() => new(_client.Object, _root, NullLogger.Instance) { UtcNow = () => _now };

    private static void CreateQuotaFile(string directory, int number, long length)
    {
        var name = $"{number:x64}_{number:x64}_{number:x64}.xmltv";
        using var file = new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write);
        file.SetLength(length);
    }

    private static ConnectionInfo Connection(
        string baseUrl = "http://first.invalid",
        string username = "user-a",
        string password = "pass-a")
        => Plugin.CreateProviderConnection(TestDataBuilder.CreateProviderConfig(baseUrl, username, password));

    private string Feed(string title, bool includeSecondChannel = false)
    {
        static string Time(DateTime value) => value.ToString("yyyyMMddHHmmss +0000", CultureInfo.InvariantCulture);
        var start = Time(_initial.AddHours(-1));
        var stop = Time(_initial.AddDays(3));
        var second = includeSecondChannel ? $"<programme channel=\"b\" start=\"{start}\" stop=\"{stop}\"><title>Other</title></programme>" : string.Empty;
        return $"<tv><programme channel=\"a\" start=\"{start}\" stop=\"{stop}\"><title>{title}</title></programme>{second}</tv>";
    }
}
