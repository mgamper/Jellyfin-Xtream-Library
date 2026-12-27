// Copyright (C) 2024  Roland Breitschaft
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Jellyfin.Xtream.Library.Api;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using ConnectionInfo = Jellyfin.Xtream.Library.Client.ConnectionInfo;

namespace Jellyfin.Xtream.Library.Tests.Api;

[Collection("PluginSingletonTests")]
public sealed class LiveTvProviderEligibilityTests : IDisposable
{
    private readonly string _tempPath = Path.Combine(Path.GetTempPath(), "test-live-provider-eligibility-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<IXtreamClient> _client = new(MockBehavior.Strict);
    private readonly LiveTvService _service;
    private readonly LiveTvController _controller;
    private readonly ProviderConfig _providerA = new() { BaseUrl = "http://a.invalid", Username = "a", Password = "a" };
    private readonly ProviderConfig _providerB = new() { BaseUrl = "http://b.invalid", Username = "b", Password = "b" };

    public LiveTvProviderEligibilityTests()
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
        var serializer = new Mock<IXmlSerializer>();
        serializer.Setup(s => s.DeserializeFromFile(It.IsAny<Type>(), It.IsAny<string>())).Returns(new PluginConfiguration());
        _ = new Plugin(appPaths.Object, serializer.Object);

        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableCatchup = true;
        config.EnableEpg = true;
        config.PublishLiveTvPlaylists = true;
        config.LiveTvEndpointAllowedIps = string.Empty;
        config.EnableChannelNameCleaning = false;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;

        _client.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo c, CancellationToken _) =>
                new List<Category> { new() { CategoryId = 10, CategoryName = c.UserName } });
        _client.Setup(c => c.GetLiveStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo c, int categoryId, CancellationToken _) =>
                new List<LiveStreamInfo> { new() { StreamId = 100, Name = c.UserName, CategoryId = categoryId } });
        _client.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo c, CancellationToken _) =>
                new List<LiveStreamInfo>
                {
                    new() { StreamId = 100, Name = c.UserName, CategoryId = 10, EpgChannelId = "shared", TvArchive = true, TvArchiveDuration = 3 },
                });
        _client.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo c, CancellationToken _) => Xmltv(c.UserName));
        _client.Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((EpgListings?)null);

        var serverPaths = new Mock<IServerApplicationPaths>();
        serverPaths.Setup(p => p.DataPath).Returns(_tempPath);
        var host = new Mock<IServerApplicationHost>();
        host.Setup(h => h.GetApiUrlForLocalAccess(It.IsAny<System.Net.IPAddress>(), It.IsAny<bool>()))
            .Returns("http://127.0.0.1:8096");
        _service = new LiveTvService(_client.Object, new Mock<IDispatcharrClient>(MockBehavior.Strict).Object, serverPaths.Object, host.Object, NullLogger<LiveTvService>.Instance);
        _controller = new LiveTvController(_service, _client.Object, NullLogger<LiveTvController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OutputsUseEligibleSecondaryProviderWhenFirstIsDisabledOrInvalid(bool disabled)
    {
        var first = disabled ? _providerA : new ProviderConfig();
        first.IsEnabled = !disabled;
        Plugin.Instance.Configuration.Providers = new() { first, _providerB };

        await AssertOutputsAsync(("xtream_1_100", "b"));

        _client.Verify(c => c.GetAllLiveStreamsAsync(It.Is<ConnectionInfo>(connection => connection.UserName == "b"), It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.GetAllLiveStreamsAsync(It.Is<ConnectionInfo>(connection => connection.UserName != "b"), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OutputsKeepProviderSpecificChannelAndProgrammeIdsAcrossReorderAndRemoval()
    {
        var config = Plugin.Instance.Configuration;
        config.Providers = new() { _providerA, _providerB };
        await AssertOutputsAsync(("xtream_100", "a"), ("xtream_1_100", "b"));

        config.Providers = new() { _providerB, _providerA };
        await AssertOutputsAsync(("xtream_100", "b"), ("xtream_1_100", "a"));

        config.Providers = new() { _providerB };
        await AssertOutputsAsync(("xtream_100", "b"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OutputsRejectWhenNoProviderIsEligible(bool disabled)
    {
        var provider = disabled ? _providerA : new ProviderConfig();
        provider.IsEnabled = !disabled;
        Plugin.Instance.Configuration.Providers = new() { provider };

        foreach (var result in await GetOutputsAsync())
        {
            var error = result.Should().BeOfType<ContentResult>().Subject;
            error.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
            error.Content.Should().Be("No enabled provider has configured credentials.");
        }

        _client.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiscoveryUsesSelectedEligibleProviderWhenFirstIsDisabledOrInvalid(bool disabled)
    {
        var first = disabled ? _providerA : new ProviderConfig();
        first.IsEnabled = !disabled;
        Plugin.Instance.Configuration.Providers = new() { first, _providerB };

        var categories = await _controller.GetLiveCategories(_providerB.ProviderId, CancellationToken.None);
        var channels = await _controller.GetLiveChannels(10, _providerB.ProviderId, CancellationToken.None);
        var categoryList = ((OkObjectResult)categories.Result!).Value.Should().BeAssignableTo<IEnumerable<CategoryDto>>().Subject;
        var channelList = ((OkObjectResult)channels.Result!).Value.Should().BeAssignableTo<IEnumerable<LiveChannelDto>>().Subject;
        categoryList.Should().ContainSingle(c => c.CategoryId == 10 && c.CategoryName == "b");
        channelList.Should().ContainSingle(c => c.StreamId == 100 && c.Name == "b");
        _client.Verify(c => c.GetLiveCategoryAsync(It.Is<ConnectionInfo>(c =>
            c.UserName == "b" && c.RequestPolicy != null && c.RequestPolicy.RequestDelayMs == _providerB.RequestDelayMs
            && c.RequestPolicy.MaxConcurrency == _providerB.SyncParallelism), It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.GetLiveStreamsByCategoryAsync(It.Is<ConnectionInfo>(c =>
            c.UserName == "b" && c.RequestPolicy != null && c.RequestPolicy.RequestDelayMs == _providerB.RequestDelayMs
            && c.RequestPolicy.MaxConcurrency == _providerB.SyncParallelism), 10, It.IsAny<CancellationToken>()), Times.Once);
        _client.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DiscoveryUsesStableProviderIdAcrossReorderAndRemovalWithOverlappingNumericIds()
    {
        var config = Plugin.Instance.Configuration;
        config.Providers = new() { _providerA, _providerB };
        foreach (var providers in new[] { new[] { _providerA, _providerB }, new[] { _providerB, _providerA }, new[] { _providerB } })
        {
            config.Providers = providers.ToList();
            var categories = await _controller.GetLiveCategories(_providerB.ProviderId, CancellationToken.None);
            var channels = await _controller.GetLiveChannels(10, _providerB.ProviderId, CancellationToken.None);
            ((IEnumerable<CategoryDto>)((OkObjectResult)categories.Result!).Value!).Should().ContainSingle(c => c.CategoryId == 10 && c.CategoryName == "b");
            ((IEnumerable<LiveChannelDto>)((OkObjectResult)channels.Result!).Value!).Should().ContainSingle(c => c.StreamId == 100 && c.Name == "b");
        }

        var removed = await _controller.GetLiveCategories(_providerA.ProviderId, CancellationToken.None);
        removed.Result.Should().BeOfType<BadRequestObjectResult>();
        _client.Verify(c => c.GetLiveCategoryAsync(It.Is<ConnectionInfo>(c => c.UserName == "b"), It.IsAny<CancellationToken>()), Times.Exactly(3));
        _client.Verify(c => c.GetLiveStreamsByCategoryAsync(It.Is<ConnectionInfo>(c => c.UserName == "b"), 10, It.IsAny<CancellationToken>()), Times.Exactly(3));
        _client.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DiscoveryRejectsMissingDisabledUnknownAndAmbiguousProviderIdsWithoutRequests()
    {
        _providerA.IsEnabled = false;
        var invalid = new ProviderConfig();
        Plugin.Instance.Configuration.Providers = new() { _providerA, _providerB, invalid };
        foreach (var id in new string?[] { null, string.Empty, "unknown", _providerA.ProviderId, invalid.ProviderId })
        {
            (await _controller.GetLiveCategories(id, CancellationToken.None)).Result.Should().BeOfType<BadRequestObjectResult>();
            (await _controller.GetLiveChannels(10, id, CancellationToken.None)).Result.Should().BeOfType<BadRequestObjectResult>();
        }

        _providerA.ProviderId = _providerB.ProviderId;
        (await _controller.GetLiveCategories(_providerB.ProviderId, CancellationToken.None)).Result.Should().BeOfType<BadRequestObjectResult>();
        (await _controller.GetLiveChannels(10, _providerB.ProviderId, CancellationToken.None)).Result.Should().BeOfType<BadRequestObjectResult>();
        _client.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DiscoveryPropagatesCancellation()
    {
        Plugin.Instance.Configuration.Providers = new() { _providerB };
        using var source = new CancellationTokenSource();
        source.Cancel();
        _client.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), source.Token))
            .Returns(Task.FromCanceled<List<Category>>(source.Token));
        _client.Setup(c => c.GetLiveStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 10, source.Token))
            .Returns(Task.FromCanceled<List<LiveStreamInfo>>(source.Token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _controller.GetLiveCategories(_providerB.ProviderId, source.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _controller.GetLiveChannels(10, _providerB.ProviderId, source.Token));
        _client.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), source.Token), Times.Once);
        _client.Verify(c => c.GetLiveStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 10, source.Token), Times.Once);
        _client.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DiscoveryRejectsResultsWhenConfigurationChangesDuringRequests()
    {
        var config = Plugin.Instance.Configuration;
        config.Providers = new() { _providerB };
        var categories = new TaskCompletionSource<List<Category>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var channels = new TaskCompletionSource<List<LiveStreamInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>())).Returns(categories.Task);
        _client.Setup(c => c.GetLiveStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 10, It.IsAny<CancellationToken>())).Returns(channels.Task);

        var categoryRequest = _controller.GetLiveCategories(_providerB.ProviderId, CancellationToken.None);
        var channelRequest = _controller.GetLiveChannels(10, _providerB.ProviderId, CancellationToken.None);
        Plugin.Instance.UpdateConfiguration(config);
        categories.SetResult(new List<Category>());
        channels.SetResult(new List<LiveStreamInfo>());

        (await categoryRequest).Result.Should().BeOfType<ConflictObjectResult>();
        (await channelRequest).Result.Should().BeOfType<ConflictObjectResult>();
    }

    [Fact]
    public void OutputAndDiscoveryAuthorizationAttributesRemainUnchanged()
    {
        foreach (var name in new[] { nameof(LiveTvController.GetM3UPlaylist), nameof(LiveTvController.GetCatchupM3UPlaylist), nameof(LiveTvController.GetEpgXml) })
        {
            typeof(LiveTvController).GetMethod(name)!.GetCustomAttributes(typeof(AllowAnonymousAttribute), false).Should().ContainSingle();
        }

        foreach (var name in new[] { nameof(LiveTvController.GetLiveCategories), nameof(LiveTvController.GetLiveChannels) })
        {
            var attribute = typeof(LiveTvController).GetMethod(name)!.GetCustomAttributes(typeof(AuthorizeAttribute), false)
                .Cast<AuthorizeAttribute>().Should().ContainSingle().Subject;
            attribute.Policy.Should().Be("RequiresElevation");
        }
    }

    public void Dispose()
    {
        _service.Dispose();
        if (Directory.Exists(_tempPath))
        {
            Directory.Delete(_tempPath, recursive: true);
        }
    }

    private static string Xmltv(string title)
    {
        var start = DateTimeOffset.UtcNow.AddMinutes(-10).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var end = DateTimeOffset.UtcNow.AddMinutes(30).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        return $"<tv><programme channel=\"shared\" start=\"{start} +0000\" stop=\"{end} +0000\"><title>{title}</title></programme></tv>";
    }

    private async Task<IActionResult[]> GetOutputsAsync() =>
    [
        await _controller.GetM3UPlaylist(CancellationToken.None),
        await _controller.GetCatchupM3UPlaylist(CancellationToken.None),
        await _controller.GetEpgXml(CancellationToken.None),
    ];

    private async Task AssertOutputsAsync(params (string Id, string Name)[] expected)
    {
        var outputs = await GetOutputsAsync();
        var playlist = outputs[0].Should().BeOfType<ContentResult>().Subject;
        var catchup = outputs[1].Should().BeOfType<ContentResult>().Subject;
        var guide = outputs[2].Should().BeOfType<ContentResult>().Subject;
        playlist.StatusCode.Should().BeNull();
        catchup.StatusCode.Should().BeNull();
        guide.StatusCode.Should().BeNull();

        var document = XDocument.Parse(guide.Content!);
        var channels = document.Root!.Elements("channel").ToDictionary(e => (string)e.Attribute("id")!, e => e.Element("display-name")!.Value);
        var programmes = document.Root.Elements("programme").ToDictionary(e => (string)e.Attribute("channel")!, e => e.Element("title")!.Value);
        channels.Count.Should().Be(expected.Length);
        programmes.Count.Should().Be(expected.Length);
        foreach (var (id, name) in expected)
        {
            playlist.Content!.Split('\n').Should().Contain(line => line.Contains($"tvg-id=\"{id}\"") && line.EndsWith("," + name));
            catchup.Content!.Split('\n').Should().Contain(line => line.Contains($"tvg-id=\"{id}\"") && line.EndsWith("," + name));
            channels[id].Should().Be(name);
            programmes[id].Should().Be(name);
        }
    }
}
