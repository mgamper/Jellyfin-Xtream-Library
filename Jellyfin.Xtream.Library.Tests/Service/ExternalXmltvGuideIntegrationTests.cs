// Copyright (C) 2024  Roland Breitschaft

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Jellyfin.Xtream.Library;
using Jellyfin.Xtream.Library.Api;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Configuration;
using Jellyfin.Xtream.Library.Service;
using Jellyfin.Xtream.Library.Tests.Helpers;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SkiaSharp;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

[Collection("PluginSingletonTests")]
public sealed class ExternalXmltvGuideIntegrationTests : IDisposable
{
    private readonly string _dataPath = Path.Combine(AppContext.BaseDirectory, "external-xmltv-guide-" + Guid.NewGuid().ToString("N"));
    private readonly HttpClient _httpClient;
    private readonly MockHttpMessageHandler _handler;
    private readonly Mock<IXtreamClient> _xtreamClient = new();
    private readonly LiveTvService _liveTvService;
    private readonly ExternalXmltvCacheStore _externalXmltvCacheStore;
    private readonly ExternalXmltvAggregator _externalXmltvAggregator;
    private readonly LogoHandler _logoHandler = new();
    private readonly ExternalChannelLogoCache _logoCache;
    private DateTimeOffset _cacheNow = DateTimeOffset.UtcNow;

    public ExternalXmltvGuideIntegrationTests()
    {
        var provider = TestDataBuilder.CreateProviderConfig();
        var now = DateTimeOffset.UtcNow;
        var firstSourceUrl = "http://first.invalid/guide.xml";
        var secondSourceUrl = "http://second.invalid/guide.xml";
        _handler = new MockHttpMessageHandler(new Dictionary<string, string>
        {
            [firstSourceUrl] = CreateExternalFeed("External first", "http://first.invalid"),
            [secondSourceUrl] = CreateExternalFeed("External second", "http://second.invalid"),
        });
        _httpClient = new HttpClient(_handler);

        var appPaths = new Mock<IApplicationPaths>();
        appPaths.Setup(p => p.PluginConfigurationsPath).Returns(_dataPath);
        appPaths.Setup(p => p.DataPath).Returns(_dataPath);
        appPaths.Setup(p => p.ProgramDataPath).Returns(_dataPath);
        appPaths.Setup(p => p.CachePath).Returns(_dataPath);
        appPaths.Setup(p => p.LogDirectoryPath).Returns(_dataPath);
        appPaths.Setup(p => p.ConfigurationDirectoryPath).Returns(_dataPath);
        appPaths.Setup(p => p.TempDirectory).Returns(_dataPath);
        appPaths.Setup(p => p.PluginsPath).Returns(_dataPath);
        appPaths.Setup(p => p.WebPath).Returns(_dataPath);
        appPaths.Setup(p => p.ProgramSystemPath).Returns(_dataPath);
        var xmlSerializer = new Mock<IXmlSerializer>();
        xmlSerializer
            .Setup(s => s.DeserializeFromFile(It.IsAny<Type>(), It.IsAny<string>()))
            .Returns(new PluginConfiguration());
        _ = new Plugin(appPaths.Object, xmlSerializer.Object);

        var firstSource = CreateSource("first", firstSourceUrl, provider.ProviderId);
        var secondSource = CreateSource("second", secondSourceUrl, provider.ProviderId);
        var config = Plugin.Instance.Configuration;
        config.Providers.Clear();
        config.Providers.Add(provider);
        config.EnableLiveTv = true;
        config.EnableEpg = true;
        config.EnableExternalXmltvSources = true;
        config.EnableChannelNameCleaning = false;
        config.ChannelOverrides = "2=Channel B|2|http://override.invalid/channel-b.png";
        config.ExternalXmltvSources = new List<ExternalXmltvSource> { firstSource, secondSource };
        config.EpgCacheMinutes = 0;

        var client = _xtreamClient;
        client
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category>());
        client
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo>
            {
                new() { StreamId = 1, Num = 1, Name = "Channel A", EpgChannelId = "provider-a", StreamIcon = "http://provider.invalid/channel-a.png" },
                new() { StreamId = 2, Num = 2, Name = "Channel B", EpgChannelId = "provider-b" },
                new() { StreamId = 3, Num = 3, Name = "Channel C", EpgChannelId = "provider-c" },
                new() { StreamId = 4, Num = 4, Name = "Channel D", EpgChannelId = "provider-d" },
            });
        client
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateProviderFeed(now));

        var serverAppPaths = new Mock<IServerApplicationPaths>();
        serverAppPaths.Setup(p => p.DataPath).Returns(_dataPath);
        var appHost = new Mock<IServerApplicationHost>();
        appHost.Setup(h => h.GetApiUrlForLocalAccess(It.IsAny<IPAddress>(), It.IsAny<bool>()))
            .Returns("http://127.0.0.1:8096");

        var fetcher = new ExternalXmltvFetcher(NullLogger<ExternalXmltvFetcher>.Instance, _httpClient);
        var parser = new ExternalXmltvParser(NullLogger<ExternalXmltvParser>.Instance);
        _externalXmltvCacheStore = new ExternalXmltvCacheStore(
            Path.Combine(_dataPath, "external-xmltv-cache"),
            NullLogger<ExternalXmltvCacheStore>.Instance);
        _externalXmltvAggregator = new ExternalXmltvAggregator(
            fetcher,
            parser,
            _externalXmltvCacheStore,
            NullLogger<ExternalXmltvAggregator>.Instance);
        _logoHandler.Bytes = CreateLogo(SKColors.Red);
        _logoCache = new ExternalChannelLogoCache(
            Path.Combine(_dataPath, "external-logos"),
            NullLogger<ExternalChannelLogoCache>.Instance,
            _logoHandler,
            () => _cacheNow);
        _liveTvService = new LiveTvService(
            client.Object,
            new Mock<IDispatcharrClient>().Object,
            serverAppPaths.Object,
            appHost.Object,
            NullLogger<LiveTvService>.Instance,
            externalXmltvAggregator: _externalXmltvAggregator,
            externalChannelLogoCache: _logoCache);
        _liveTvService.EpgUtcNow = () => now;
        _liveTvService.EpgCacheUtcNow = () => _cacheNow.UtcDateTime;
    }

    public void Dispose()
    {
        _liveTvService.Dispose();
        _externalXmltvAggregator.Dispose();
        _externalXmltvCacheStore.Dispose();
        _logoCache.Dispose();
        _httpClient.Dispose();
        if (Directory.Exists(_dataPath))
        {
            Directory.Delete(_dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task ProviderProgrammesWinAndFirstExternalSourceFillsOnlyMissingChannels()
    {
        var document = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));

        var programmes = document.Root!.Elements("programme").ToList();
        programmes.Should().ContainSingle(p => p.Attribute("channel")!.Value == "xtream_1")
            .Which.Element("title")!.Value.Should().Be("Provider listing");
        programmes.Should().ContainSingle(p => p.Attribute("channel")!.Value == "xtream_2")
            .Which.Element("title")!.Value.Should().Be("External first channel-b");
        programmes.Should().ContainSingle(p => p.Attribute("channel")!.Value == "xtream_3")
            .Which.Element("title")!.Value.Should().Be("External first channel-c");
        programmes.Should().ContainSingle(p => p.Attribute("channel")!.Value == "xtream_4")
            .Which.Element("title")!.Value.Should().Be("External first channel-d");
        programmes.Should().NotContain(p => p.Element("title")!.Value.StartsWith("External second", StringComparison.Ordinal));

        var channelA = FindChannel(document, "Channel A");
        var channelB = FindChannel(document, "Channel B");
        var channelC = FindChannel(document, "Channel C");
        var channelD = FindChannel(document, "Channel D");
        channelA.Element("icon")!.Attribute("src")!.Value.Should().Be("http://provider.invalid/channel-a.png");
        channelB.Element("icon")!.Attribute("src")!.Value.Should().Be("http://override.invalid/channel-b.png");
        var fallbackUrl = channelC.Element("icon")!.Attribute("src")!.Value;
        fallbackUrl.Should().StartWith("http://127.0.0.1:8096/XtreamLibrary/ExternalChannelLogo/");
        _liveTvService.GetExternalChannelLogo(fallbackUrl.Split('/').Last())!.Bytes.Should().Equal(_logoHandler.Bytes);
        channelD.Element("icon").Should().BeNull();
        _logoHandler.Requests.Should().Be(1);

        _handler.RequestCounts.Count.Should().Be(2);
        _handler.RequestCounts["http://first.invalid/guide.xml"].Should().Be(1);
        _handler.RequestCounts["http://second.invalid/guide.xml"].Should().Be(1);
    }

    [Fact]
    public async Task InvalidIntervalsDoNotBlockLaterSourcesOrProviderProgrammes()
    {
        var now = DateTimeOffset.UtcNow;
        var firstFeed = "<tv>"
            + Channel("external-a", "http://first.invalid/channel-a.png")
            + Channel("external-b", "http://first.invalid/channel-b.png")
            + Channel("external-c", "http://first.invalid/channel-c.png")
            + Channel("external-d", "file:///etc/passwd")
            + IntervalProgramme("external-a", "Invalid provider duplicate", now, now.AddMinutes(-1))
            + IntervalProgramme("external-b", "Zero length", now, now)
            + IntervalProgramme("external-b", "Reverse interval", now, now.AddMinutes(-1))
            + IntervalProgramme("external-c", "Mixed invalid", now, now)
            + Programme("external-c", "Mixed valid", now)
            + Programme("external-d", "First source valid", now)
            + "</tv>";
        _handler.SetResponse("http://first.invalid/guide.xml", firstFeed);

        var document = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        var programmes = document.Root!.Elements("programme").ToList();

        programmes.Should().ContainSingle(p => p.Attribute("channel")!.Value == "xtream_1")
            .Which.Element("title")!.Value.Should().Be("Provider listing");
        programmes.Should().ContainSingle(p => p.Attribute("channel")!.Value == "xtream_2")
            .Which.Element("title")!.Value.Should().Be("External second channel-b");
        programmes.Should().ContainSingle(p => p.Attribute("channel")!.Value == "xtream_3")
            .Which.Element("title")!.Value.Should().Be("Mixed valid");
        programmes.Should().ContainSingle(p => p.Attribute("channel")!.Value == "xtream_4")
            .Which.Element("title")!.Value.Should().Be("First source valid");
        programmes.Should().NotContain(p => p.Element("title")!.Value.Contains("invalid", StringComparison.OrdinalIgnoreCase)
            || p.Element("title")!.Value == "Zero length"
            || p.Element("title")!.Value == "Reverse interval");
        FindChannel(document, "Channel B").Should().NotBeNull();
        FindChannel(document, "Channel C").Should().NotBeNull();
        _handler.RequestCounts["http://first.invalid/guide.xml"].Should().Be(1);
        _handler.RequestCounts["http://second.invalid/guide.xml"].Should().Be(1);
        _xtreamClient.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        _xtreamClient.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ChangedFallbackBytesDoNotChangeChannelIdentityOrProviderLogo()
    {
        Plugin.Instance.Configuration.ExternalXmltvSources[0].RefreshIntervalHours = 24;
        Plugin.Instance.Configuration.EpgCacheMinutes = 60_000;
        var first = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        var oldChannel = FindChannel(first, "Channel C");
        var oldUrl = oldChannel.Element("icon")!.Attribute("src")!.Value;
        _logoHandler.Bytes = CreateLogo(SKColors.Blue);
        _cacheNow = _cacheNow.AddHours(23);
        _liveTvService.InvalidateCache();
        var beforeDue = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        FindChannel(beforeDue, "Channel C").Element("icon")!.Attribute("src")!.Value.Should().Be(oldUrl);
        _logoHandler.Requests.Should().Be(1);
        _cacheNow = _cacheNow.AddHours(1);

        var second = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        var newChannel = FindChannel(second, "Channel C");
        var newUrl = newChannel.Element("icon")!.Attribute("src")!.Value;

        newChannel.Attribute("id")!.Value.Should().Be(oldChannel.Attribute("id")!.Value);
        newUrl.Should().NotBe(oldUrl);
        _liveTvService.GetExternalChannelLogo(newUrl.Split('/').Last())!.Bytes.Should().Equal(_logoHandler.Bytes);
        FindChannel(second, "Channel A").Element("icon")!.Attribute("src")!.Value.Should().Be("http://provider.invalid/channel-a.png");
        FindChannel(second, "Channel B").Element("icon")!.Attribute("src")!.Value.Should().Be("http://override.invalid/channel-b.png");
        _logoHandler.Requests.Should().Be(2);
    }

    [Theory]
    [InlineData(1000000000, 8760)]
    [InlineData(int.MaxValue, 8760)]
    [InlineData(0, 1)]
    [InlineData(-1, 1)]
    public async Task InvalidLegacyIntervalDoesNotBreakGuideOrLogoRefresh(int hours, int expectedHours)
    {
        var config = Plugin.Instance.Configuration;
        config.ExternalXmltvSources[0].RefreshIntervalHours = hours;
        config.ExternalXmltvSources[1].RefreshIntervalHours = 8760;
        config.EpgCacheMinutes = 1_000_000;

        var first = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        FindChannel(first, "Channel C").Element("icon").Should().NotBeNull();
        _logoHandler.Requests.Should().Be(1);

        _cacheNow = _cacheNow.AddHours(expectedHours).AddMinutes(-1);
        _liveTvService.InvalidateCache();
        var beforeDue = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        FindChannel(beforeDue, "Channel C").Element("icon").Should().NotBeNull();
        _logoHandler.Requests.Should().Be(1);

        _cacheNow = _cacheNow.AddMinutes(1);
        var atDue = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        FindChannel(atDue, "Channel C").Element("icon").Should().NotBeNull();
        _logoHandler.Requests.Should().Be(2);
    }

    [Fact]
    public async Task RemovingSourcesReconcilesLogosWithoutDeletingSharedReferences()
    {
        var first = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        var id = FindChannel(first, "Channel C").Element("icon")!.Attribute("src")!.Value.Split('/').Last();
        var sources = Plugin.Instance.Configuration.ExternalXmltvSources;

        sources[0].Enabled = false;
        _liveTvService.InvalidateCache();
        var second = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        FindChannel(second, "Channel C").Element("icon")!.Attribute("src")!.Value.Should().EndWith(id);

        sources.RemoveAt(0);
        _liveTvService.InvalidateCache();
        await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        _logoCache.GetById(id).Should().NotBeNull();

        sources.Clear();
        _liveTvService.InvalidateCache();
        await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        _logoCache.GetById(id).Should().BeNull();
    }

    [Fact]
    public async Task RemovingMappingRetiresItsUnsharedLogo()
    {
        var first = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        var id = FindChannel(first, "Channel C").Element("icon")!.Attribute("src")!.Value.Split('/').Last();
        foreach (var source in Plugin.Instance.Configuration.ExternalXmltvSources)
        {
            source.ChannelMappings.RemoveAll(mapping => mapping.StreamId == 3);
        }

        _liveTvService.InvalidateCache();
        var second = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        FindChannel(second, "Channel C").Element("icon").Should().BeNull();
        _logoCache.GetById(id).Should().BeNull();
    }

    [Fact]
    public async Task DisabledSourcesRetainTheirConfiguredLogoReferences()
    {
        var first = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        var id = FindChannel(first, "Channel C").Element("icon")!.Attribute("src")!.Value.Split('/').Last();
        foreach (var source in Plugin.Instance.Configuration.ExternalXmltvSources)
        {
            source.Enabled = false;
        }

        _liveTvService.InvalidateCache();
        await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        _logoHandler.Requests.Should().Be(1);
        _logoCache.GetById(id).Should().NotBeNull();
    }

    [Fact]
    public async Task ChangedIconUrlFailureKeepsOwnerLastGoodLogo()
    {
        var source = Plugin.Instance.Configuration.ExternalXmltvSources[0];
        source.RefreshIntervalHours = 1;
        var first = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        var oldUrl = FindChannel(first, "Channel C").Element("icon")!.Attribute("src")!.Value;

        _handler.SetResponse(source.SourceUrl, CreateExternalFeed("External first", "http://changed.invalid"));
        _logoHandler.Status = HttpStatusCode.InternalServerError;
        foreach (var path in Directory.EnumerateFiles(Path.Combine(_dataPath, "external-xmltv-cache"), "*.xmltv"))
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-2));
        }

        _liveTvService.InvalidateCache();
        var second = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));

        FindChannel(second, "Channel C").Element("icon")!.Attribute("src")!.Value.Should().Be(oldUrl);
        _liveTvService.GetExternalChannelLogo(oldUrl.Split('/').Last()).Should().NotBeNull();
    }

    [Fact]
    public async Task OwnershipLedgerFailureDoesNotRemoveUsableGuideLogo()
    {
        var first = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        var oldUrl = FindChannel(first, "Channel C").Element("icon")!.Attribute("src")!.Value;
        File.WriteAllText(Path.Combine(_dataPath, "external-logos", "ownership.json"), "corrupt");
        _liveTvService.InvalidateCache();

        var second = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));

        FindChannel(second, "Channel C").Element("icon")!.Attribute("src")!.Value.Should().Be(oldUrl);
        _liveTvService.GetExternalChannelLogo(oldUrl.Split('/').Last()).Should().NotBeNull();
    }

    [Fact]
    public async Task ConfigurationReplacementDuringDownloadDoesNotRetainRemovedOwner()
    {
        _logoHandler.Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var guideTask = _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        await _logoHandler.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        try
        {
            Plugin.Instance.UpdateConfiguration(new PluginConfiguration());
        }
        finally
        {
            _logoHandler.Release.SetResult();
        }

        await guideTask;
        var id = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(_logoHandler.Bytes));
        _logoCache.GetById(id).Should().BeNull();
    }

    [Fact]
    public async Task AmbiguousSourceConfigurationDefersLogoReconciliation()
    {
        var first = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        var id = FindChannel(first, "Channel C").Element("icon")!.Attribute("src")!.Value.Split('/').Last();
        var config = Plugin.Instance.Configuration;
        config.EnableExternalXmltvSources = false;
        config.ExternalXmltvSources[0].ChannelMappings.Clear();
        config.ExternalXmltvSources[1].SourceId = config.ExternalXmltvSources[0].SourceId;
        _liveTvService.InvalidateCache();

        await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        _logoCache.GetById(id).Should().NotBeNull();
    }

    [Fact]
    public async Task LogoEndpointServesOnlyCachedContentAndHonorsAllowList()
    {
        var document = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        var url = FindChannel(document, "Channel C").Element("icon")!.Attribute("src")!.Value;
        var id = url.Split('/').Last();
        var controller = new LiveTvController(
            _liveTvService,
            new Mock<IXtreamClient>().Object,
            NullLogger<LiveTvController>.Instance);

        var response = controller.GetExternalChannelLogo(id).Should().BeOfType<FileContentResult>().Subject;
        response.FileContents.Should().Equal(_logoHandler.Bytes);
        response.ContentType.Should().Be("image/png");
        controller.GetExternalChannelLogo("../bad").Should().BeOfType<NotFoundResult>();
        Plugin.Instance.Configuration.LiveTvEndpointAllowedIps = "127.0.0.1";
        controller.GetExternalChannelLogo(id).Should().BeOfType<NotFoundResult>();
        _logoHandler.Requests.Should().Be(1);
    }

    [Fact]
    public async Task FailedLogoRefreshDoesNotForceExtraGuideRegenerations()
    {
        Plugin.Instance.Configuration.EpgCacheMinutes = 30;
        var first = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        var oldUrl = FindChannel(first, "Channel C").Element("icon")!.Attribute("src")!.Value;
        _cacheNow = _cacheNow.AddHours(24);
        _logoHandler.Status = HttpStatusCode.InternalServerError;
        var failed = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        FindChannel(failed, "Channel C").Element("icon")!.Attribute("src")!.Value.Should().Be(oldUrl);
        _logoHandler.Requests.Should().Be(2);

        _cacheNow = _cacheNow.AddMinutes(5);
        _logoHandler.Status = HttpStatusCode.OK;
        _logoHandler.Bytes = CreateLogo(SKColors.Blue);
        await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        _logoHandler.Requests.Should().Be(2);
        _cacheNow = _cacheNow.AddMinutes(25);
        var retried = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        FindChannel(retried, "Channel C").Element("icon")!.Attribute("src")!.Value.Should().NotBe(oldUrl);
        _logoHandler.Requests.Should().Be(3);
    }

    private static byte[] CreateLogo(SKColor color)
    {
        using var bitmap = new SKBitmap(2, 2);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private sealed class LogoHandler : HttpMessageHandler
    {
        public byte[] Bytes { get; set; } = Array.Empty<byte>();

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource? Release { get; set; }

        public int Requests { get; private set; }

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Started.TrySetResult();
            if (Release != null)
            {
                await Release.Task.WaitAsync(cancellationToken);
            }

            return new HttpResponseMessage(Status) { Content = new ByteArrayContent(Bytes) };
        }
    }

    private static XElement FindChannel(XDocument document, string name)
        => document.Root!.Elements("channel").Single(
            channel => channel.Elements("display-name").First().Value == name);

    private static ExternalXmltvSource CreateSource(string sourceId, string sourceUrl, string providerId)
    {
        var source = new ExternalXmltvSource
        {
            SourceId = sourceId,
            SourceUrl = sourceUrl,
            EnableAutoMatch = false,
        };
        source.ChannelMappings.AddRange(new[]
        {
            CreateMapping("external-a", providerId, 1),
            CreateMapping("external-b", providerId, 2),
            CreateMapping("external-c", providerId, 3),
            CreateMapping("external-d", providerId, 4),
        });
        return source;
    }

    private static ExternalChannelMapping CreateMapping(string externalChannelId, string providerId, int streamId)
        => new()
        {
            ExternalChannelId = externalChannelId,
            ProviderId = providerId,
            StreamId = streamId,
            IsManual = true,
        };

    private static string CreateProviderFeed(DateTimeOffset now)
        => $"<tv>{Programme("provider-a", "Provider listing", now)}</tv>";

    private static string CreateExternalFeed(string titlePrefix, string iconHost)
        => "<tv>"
            + Channel("external-a", $"{iconHost}/channel-a.png")
            + Channel("external-b", $"{iconHost}/channel-b.png")
            + Channel("external-c", $"{iconHost}/channel-c.png")
            + Channel("external-d", "file:///etc/passwd")
            + Programme("external-a", $"{titlePrefix} channel-a", DateTimeOffset.UtcNow)
            + Programme("external-b", $"{titlePrefix} channel-b", DateTimeOffset.UtcNow)
            + Programme("external-c", $"{titlePrefix} channel-c", DateTimeOffset.UtcNow)
            + Programme("external-d", $"{titlePrefix} channel-d", DateTimeOffset.UtcNow)
            + "</tv>";

    private static string Channel(string channelId, string iconUrl)
        => $"<channel id=\"{channelId}\"><display-name>{channelId}</display-name><icon src=\"{iconUrl}\" /></channel>";

    private static string Programme(string channelId, string title, DateTimeOffset now)
        => $"<programme start=\"{XmltvTime(now.AddMinutes(-5))}\" stop=\"{XmltvTime(now.AddMinutes(55))}\" channel=\"{channelId}\"><title>{title}</title></programme>";

    private static string IntervalProgramme(string channelId, string title, DateTimeOffset start, DateTimeOffset stop)
        => $"<programme start=\"{XmltvTime(start)}\" stop=\"{XmltvTime(stop)}\" channel=\"{channelId}\"><title>{title}</title></programme>";

    private static string XmltvTime(DateTimeOffset value)
        => value.UtcDateTime.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture) + " +0000";

    private sealed class MockHttpMessageHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _responses;

        public MockHttpMessageHandler(Dictionary<string, string> responses)
        {
            _responses = responses;
        }

        public Dictionary<string, int> RequestCounts { get; } = new(StringComparer.Ordinal);

        public void SetResponse(string url, string xml) => _responses[url] = xml;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            RequestCounts[url] = RequestCounts.GetValueOrDefault(url) + 1;
            if (!_responses.TryGetValue(url, out var xml))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(xml, Encoding.UTF8, "application/xml"),
            });
        }
    }
}
