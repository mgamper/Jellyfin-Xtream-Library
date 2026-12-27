// Copyright (C) 2024  Roland Breitschaft

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// An upstream XMLTV that breaks off part way. The reader cannot move past broken markup, so the
// document has to go to the JSON fallback as a whole, and quickly: this build runs under the lock
// every Epg.xml request waits on.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Configuration;
using Jellyfin.Xtream.Library.Service;
using Jellyfin.Xtream.Library.Tests.Helpers;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

[Collection("PluginSingletonTests")]
public sealed class XmltvPassthroughTests : IDisposable
{
    private readonly string _tempPath = Path.Combine(Path.GetTempPath(), "test-xmltv-passthrough-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<IXtreamClient> _client = new();
    private readonly LiveTvService _liveTvService;

    public XmltvPassthroughTests()
    {
        _client
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category>());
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

        var config = Plugin.Instance.Configuration;
        config.Providers.Add(TestDataBuilder.CreateProviderConfig());
        config.EnableLiveTv = true;
        config.EnableEpg = true;
        config.EnableChannelNameCleaning = false;

        var serverAppPaths = new Mock<IServerApplicationPaths>();
        serverAppPaths.Setup(p => p.DataPath).Returns(_tempPath);
        var appHost = new Mock<IServerApplicationHost>();
        appHost.Setup(h => h.GetApiUrlForLocalAccess(It.IsAny<System.Net.IPAddress>(), It.IsAny<bool>()))
            .Returns("http://127.0.0.1:8096");
        _liveTvService = new LiveTvService(_client.Object, new Mock<IDispatcharrClient>().Object, serverAppPaths.Object, appHost.Object, NullLogger<LiveTvService>.Instance);
    }

    public void Dispose()
    {
        _liveTvService.Dispose();
        if (Directory.Exists(_tempPath))
        {
            Directory.Delete(_tempPath, recursive: true);
        }
    }

    private static string XmltvTime(DateTimeOffset t) => t.UtcDateTime.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture) + " +0000";

    [Fact]
    public async Task AProgrammeListedTwiceWithAnOffsetAppearsOnce()
    {
        // Tivione's feed through Dispatcharr lists NPO 1 twice, 15 minutes apart, and Jellyfin
        // showed every programme twice, overlapping (homelab-ops #550).
        var t = DateTimeOffset.UtcNow.AddMinutes(-10);
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Num = 1, Name = "NPO 1", EpgChannelId = "1" } });
        string P(int from, int to, string title) =>
            $"<programme start=\"{XmltvTime(t.AddMinutes(from))}\" stop=\"{XmltvTime(t.AddMinutes(to))}\" channel=\"1\"><title>{title}</title></programme>";
        _client
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + P(0, 50, "Zussen") + P(50, 105, "Ik Vertrek") + P(105, 125, "Mickey") + P(125, 145, "Mickey")
                + P(15, 70, "Zussen") + P(70, 120, "Ik Vertrek")
                + "</tv>");

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);

        var titles = XDocument.Parse(xml).Descendants("programme").Select(p => p.Element("title")!.Value).ToList();
        titles.Should().Equal(new[] { "Zussen", "Ik Vertrek", "Mickey", "Mickey" },
            "the second listing repeats overlapping programmes; back-to-back episodes of the same series stay");
    }

    // GitHub #196. Jellyfin stores a copy of every programme image per programme under
    // metadata/livetv, so a setting leaves them out. Channel logos have to stay.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProgrammeIconsFollowTheSettingWhileChannelLogosStay(bool include)
    {
        Plugin.Instance.Configuration.IncludeProgramImages = include;
        Plugin.Instance.Configuration.PreferPortraitProgramImages = false;
        var t = DateTimeOffset.UtcNow.AddMinutes(-10);
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Num = 1, Name = "NPO 1", EpgChannelId = "1", StreamIcon = "http://logos/npo1.png" } });
        _client
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + $"<programme start=\"{XmltvTime(t)}\" stop=\"{XmltvTime(t.AddMinutes(30))}\" channel=\"1\"><title>Journaal</title><icon src=\"http://img/journaal.jpg\" /><image type=\"backdrop\">http://img/bg.jpg</image></programme>"
                + "</tv>");

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);

        var doc = XDocument.Parse(xml);
        doc.Descendants("channel").Single().Element("icon").Should().NotBeNull("the channel logo is not a programme image");
        var programme = doc.Descendants("programme").Single();
        programme.Element("title")!.Value.Should().Be("Journaal");
        if (include)
        {
            programme.Element("icon")!.Attribute("src")!.Value.Should().Be("http://img/journaal.jpg");
            programme.Element("image")!.Value.Should().Be("http://img/bg.jpg");
        }
        else
        {
            programme.Element("icon").Should().BeNull();
            programme.Element("image").Should().BeNull();
        }
    }

    [Theory]
    [InlineData("start=\"bad\" stop=\"{stop}\"")]
    [InlineData("stop=\"{stop}\"")]
    [InlineData("start=\"{start}\" stop=\"bad\"")]
    [InlineData("start=\"{start}\"")]
    [InlineData("start=\"{start}\" stop=\"{start}\"")]
    [InlineData("start=\"{stop}\" stop=\"{start}\"")]
    public async Task InvalidProgrammeIsSkippedWithoutSuppressingValidProgramme(string attributes)
    {
        var t = DateTimeOffset.UtcNow.AddMinutes(-10);
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Num = 1, Name = "NPO 1", EpgChannelId = "1" } });
        _client
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + $"<programme {attributes.Replace("{start}", XmltvTime(t), StringComparison.Ordinal).Replace("{stop}", XmltvTime(t.AddMinutes(120)), StringComparison.Ordinal)} channel=\"1\"><title>Invalid</title></programme>"
                + $"<programme start=\"{XmltvTime(t.AddMinutes(60))}\" stop=\"{XmltvTime(t.AddMinutes(70))}\" channel=\"1\"><title>Nieuws</title></programme>"
                + "</tv>");

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);

        XDocument.Parse(xml).Descendants("programme").Should().ContainSingle()
            .Which.Element("title")!.Value.Should().Be("Nieuws");
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task InvalidOnlyAggregateFallsBackOncePerProviderChannel()
    {
        var now = DateTimeOffset.UtcNow;
        SetupChannelsForFallback(
            new LiveStreamInfo { StreamId = 1, Num = 1, Name = "A", EpgChannelId = "a" },
            new LiveStreamInfo { StreamId = 2, Num = 2, Name = "B", EpgChannelId = "b" });
        _client.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync($"<tv><programme start=\"bad\" stop=\"{XmltvTime(now.AddHours(1))}\" channel=\"a\"><title>Invalid</title></programme></tv>");

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);

        XDocument.Parse(xml).Descendants("programme").Should().BeEmpty();
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 2, It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BoundaryOnlyAggregateTriggersExistingProviderFallback(bool lowerBoundary)
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        _liveTvService.EpgUtcNow = () => now;
        var boundary = lowerBoundary ? now.AddHours(-1) : now.AddDays(Plugin.Instance.Configuration.EpgDaysToFetch);
        var start = lowerBoundary ? boundary.AddMinutes(-1) : boundary;
        var stop = lowerBoundary ? boundary : boundary.AddMinutes(1);
        SetupChannelsForFallback(new LiveStreamInfo { StreamId = 1, Num = 1, Name = "A", EpgChannelId = "a" });
        _client.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync($"<tv><programme start=\"{XmltvTime(start)}\" stop=\"{XmltvTime(stop)}\" channel=\"a\"><title>Boundary</title></programme></tv>");

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);

        XDocument.Parse(xml).Descendants("programme").Should().BeEmpty();
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AllProvidersAndJsonFallbackUseOneHalfOpenWindow()
    {
        var now = new DateTimeOffset(2001, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var lower = now.AddHours(-1);
        var upper = now.AddDays(Plugin.Instance.Configuration.EpgDaysToFetch);
        var calls = 0;
        _liveTvService.EpgUtcNow = () => now.AddMinutes(calls++);

        var config = Plugin.Instance.Configuration;
        config.Providers.Add(TestDataBuilder.CreateProviderConfig(baseUrl: "http://second.example.com"));
        config.Providers.Add(TestDataBuilder.CreateProviderConfig(baseUrl: "http://third.example.com"));
        var first = config.Providers[0].BaseUrl;
        var second = config.Providers[1].BaseUrl;
        var third = config.Providers[2].BaseUrl;
        foreach (var url in new[] { first, second, third })
        {
            _client.Setup(c => c.GetAllLiveStreamsAsync(It.Is<ConnectionInfo>(x => x.BaseUrl == url), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Num = 1, Name = "Channel", EpgChannelId = "shared" } });
        }

        var intervals = new[]
        {
            (Name: "AtLower", Start: lower.AddMinutes(-10), Stop: lower),
            (Name: "SpanLower", Start: lower.AddMinutes(-10), Stop: lower.AddMinutes(10)),
            (Name: "Inside", Start: now, Stop: now.AddMinutes(10)),
            (Name: "SpanUpper", Start: upper.AddMinutes(-10), Stop: upper.AddMinutes(10)),
            (Name: "AtUpper", Start: upper, Stop: upper.AddMinutes(10)),
        };
        var aggregate = "<tv>" + string.Concat(intervals.Select(p =>
            $"<programme start=\"{XmltvTime(p.Start)}\" stop=\"{XmltvTime(p.Stop)}\" channel=\"shared\"><title>{p.Name}</title></programme>")) + "</tv>";
        _client.Setup(c => c.GetXmltvAsync(It.Is<ConnectionInfo>(x => x.BaseUrl == first), It.IsAny<CancellationToken>())).ReturnsAsync(aggregate);
        _client.Setup(c => c.GetXmltvAsync(It.Is<ConnectionInfo>(x => x.BaseUrl == second), It.IsAny<CancellationToken>())).ReturnsAsync(aggregate);
        _client.Setup(c => c.GetXmltvAsync(It.Is<ConnectionInfo>(x => x.BaseUrl == third), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv><programme start=\"bad\" stop=\"bad\" channel=\"shared\" /></tv>");
        _client.Setup(c => c.GetSimpleDataTableAsync(It.Is<ConnectionInfo>(x => x.BaseUrl == third), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EpgListings
            {
                Listings = intervals.Select(p => new EpgProgram
                {
                    StartTimestamp = p.Start.ToUnixTimeSeconds(),
                    StopTimestamp = p.Stop.ToUnixTimeSeconds(),
                    Title = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(p.Name)),
                }).ToList(),
            });

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        var programmes = XDocument.Parse(xml).Descendants("programme").ToList();
        foreach (var providerIndex in new[] { 0, 1, 2 })
        {
            programmes.Where(p => p.Attribute("channel")!.Value == XtreamTunerHost.BuildChannelId(providerIndex, 1))
                .Select(p => p.Element("title")!.Value)
                .Should().BeEquivalentTo("SpanLower", "Inside", "SpanUpper");
        }

        calls.Should().Be(1);
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // GitHub #147. The primary guide join is tvg-id to XMLTV channel id. Keep channel numbers
    // consistent too, as Jellyfin can fall back to number and then name.
    [Fact]
    public async Task EveryEpgChannelCarriesTheSameNumberAsTheM3U()
    {
        var channels = new List<LiveStreamInfo>
        {
            new() { StreamId = 1, Num = 5, Name = "Same Name", EpgChannelId = "one.uk" },
            new() { StreamId = 2, Num = 9, Name = "Same Name", EpgChannelId = "two.uk" },
        };
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channels);
        _client
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        var m3u = LiveTvService.GenerateM3U(channels, Plugin.Instance.Configuration, catchupOnly: false, "http://127.0.0.1:8096", new Dictionary<int, string>());

        var xmlChannelIds = XDocument.Parse(xml).Descendants("channel")
            .Select(c => c.Attribute("id")!.Value)
            .ToList();
        var m3uChannelIds = Regex.Matches(m3u, "tvg-id=\"([^\"]+)\"")
            .Select(m => m.Groups[1].Value)
            .ToList();
        m3uChannelIds.Should().BeEquivalentTo(xmlChannelIds, "each playlist ID must resolve directly to its XMLTV channel");

        var numberByChannelId = XDocument.Parse(xml).Descendants("channel").ToDictionary(
            c => c.Attribute("id")!.Value,
            c => c.Elements("display-name").Select(d => d.Value).Last());
        var m3uNumbers = Regex.Matches(m3u, "tvg-chno=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();

        numberByChannelId.Should().HaveCount(2);
        numberByChannelId.Values.Should().BeEquivalentTo(m3uNumbers, "the guide and the playlist have to agree on every channel number");
        numberByChannelId[XtreamTunerHost.BuildChannelId(0, 1)].Should().NotBe(numberByChannelId[XtreamTunerHost.BuildChannelId(0, 2)]);
        XDocument.Parse(xml).Descendants("channel").Select(c => c.Element("display-name")!.Value)
            .Should().OnlyContain(n => n == "Same Name", "the first display-name stays the name Jellyfin shows");
    }

    [Fact]
    public async Task ACutOffXmltvFallsBackToTheJsonGuideInsteadOfHanging()
    {
        var now = DateTimeOffset.UtcNow;
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Num = 1, Name = "A", EpgChannelId = "a" } });
        _client
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + $"<programme start=\"{XmltvTime(now.AddMinutes(-30))}\" stop=\"{XmltvTime(now.AddMinutes(30))}\" channel=\"a\"><title>On now</title></programme>"
                + $"<programme start=\"{XmltvTime(now.AddMinutes(30))}\" stop=\"{XmltvTime(now.AddMinutes(90))}\" channel=\"a\"><title>Up next</title></programme>"
                + "<programme start=");
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EpgListings
            {
                Listings = new List<EpgProgram>
                {
                    new()
                    {
                        StartTimestamp = now.AddMinutes(-30).ToUnixTimeSeconds(),
                        StopTimestamp = now.AddMinutes(30).ToUnixTimeSeconds(),
                        Title = "T24gbm93",
                        Description = string.Empty,
                    },
                },
            });

        var build = Task.Run(() => _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        var finished = await Task.WhenAny(build, Task.Delay(TimeSpan.FromSeconds(20))) == build;

        finished.Should().BeTrue("a broken document must not keep the EPG lock forever");
        var xml = await build;
        Regex.Matches(xml, "On now").Should().HaveCount(1, "what the broken pass appended is taken out again before the fallback adds its own");
    }

    [Fact]
    public async Task TwoProvidersReusingTheSameEpgChannelIdDoNotCrossOverTheProgramme()
    {
        var config = Plugin.Instance.Configuration;
        var providerA = config.Providers[0];
        var providerB = TestDataBuilder.CreateProviderConfig(baseUrl: "http://other.example.com");
        config.Providers.Add(providerB);

        var now = DateTimeOffset.UtcNow;
        var baseUrlA = providerA.BaseUrl;
        var baseUrlB = providerB.BaseUrl;

        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlA), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Num = 1, Name = "A", EpgChannelId = "shared" } });
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlB), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Num = 1, Name = "B", EpgChannelId = "shared" } });

        _client
            .Setup(c => c.GetXmltvAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlA), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + $"<programme start=\"{XmltvTime(now.AddMinutes(-30))}\" stop=\"{XmltvTime(now.AddMinutes(30))}\" channel=\"shared\"><title>From A</title></programme>"
                + "</tv>");
        _client
            .Setup(c => c.GetXmltvAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlB), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + $"<programme start=\"{XmltvTime(now.AddMinutes(-30))}\" stop=\"{XmltvTime(now.AddMinutes(30))}\" channel=\"shared\"><title>From B</title></programme>"
                + "</tv>");

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);

        xml.Should().Contain("From A").And.Contain("From B", "each provider's own programme must reach its own channel");
        Regex.Matches(xml, "<programme").Should().HaveCount(2, "neither provider's programme is dropped or duplicated onto the other's channel");

        var programmes = XDocument.Parse(xml).Descendants("programme");
        programmes.Single(p => p.Element("title")?.Value == "From A")
            .Attribute("channel")!.Value.Should().Be(XtreamTunerHost.BuildChannelId(0, 1), "provider A's programme must be rewritten to provider A's channel, not provider B's");
        programmes.Single(p => p.Element("title")?.Value == "From B")
            .Attribute("channel")!.Value.Should().Be(XtreamTunerHost.BuildChannelId(1, 1), "provider B's programme must be rewritten to provider B's channel, not provider A's");

        var m3uChannels = new List<LiveStreamInfo>
        {
            new() { ProviderIndex = 0, StreamId = 1, Num = 1, Name = "A", EpgChannelId = "shared" },
            new() { ProviderIndex = 1, StreamId = 1, Num = 1, Name = "B", EpgChannelId = "shared" },
        };
        var m3u = LiveTvService.GenerateM3U(
            m3uChannels,
            config,
            catchupOnly: false,
            "http://127.0.0.1:8096",
            new Dictionary<int, string>());
        Regex.Matches(m3u, "tvg-id=\"([^\"]+)\"")
            .Select(m => m.Groups[1].Value)
            .Should()
            .BeEquivalentTo(
                XtreamTunerHost.BuildChannelId(0, 1),
                XtreamTunerHost.BuildChannelId(1, 1));
    }

    [Fact]
    public async Task SameProviderDuplicateEpgIdKeepsCurrentSingleOwnerWithoutJsonFallback()
    {
        var now = DateTimeOffset.UtcNow;
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo>
            {
                new() { StreamId = 1, Num = 1, Name = "First", EpgChannelId = "shared" },
                new() { StreamId = 2, Num = 2, Name = "Second", EpgChannelId = "SHARED" },
            });
        _client
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + $"<programme start=\"{XmltvTime(now.AddMinutes(-10))}\" stop=\"{XmltvTime(now.AddMinutes(20))}\" channel=\"shared\"><title>Shared guide</title></programme>"
                + "</tv>");

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        var programmes = XDocument.Parse(xml).Descendants("programme").ToList();

        programmes.Should().ContainSingle();
        new[]
        {
            XtreamTunerHost.BuildChannelId(0, 1),
            XtreamTunerHost.BuildChannelId(0, 2),
        }.Should().Contain(programmes[0].Attribute("channel")!.Value);
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "a usable aggregate programme suppresses provider-wide fallback and duplicates do not trigger completion");
    }

    [Fact]
    public async Task ValidPartialXmltvDoesNotCompleteUnresolvedChannelWithJson()
    {
        var now = DateTimeOffset.UtcNow;
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo>
            {
                new() { StreamId = 1, Num = 1, Name = "Covered", EpgChannelId = "covered" },
                new() { StreamId = 2, Num = 2, Name = "Uncovered", EpgChannelId = "uncovered" },
            });
        _client
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + $"<programme start=\"{XmltvTime(now.AddMinutes(-10))}\" stop=\"{XmltvTime(now.AddMinutes(20))}\" channel=\"covered\"><title>Covered guide</title></programme>"
                + "</tv>");

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        var programmes = XDocument.Parse(xml).Descendants("programme").ToList();

        programmes.Should().ContainSingle();
        programmes[0].Attribute("channel")!.Value.Should().Be(XtreamTunerHost.BuildChannelId(0, 1));
        programmes[0].Element("title")!.Value.Should().Be("Covered guide");
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "partial aggregate success does not trigger per-channel JSON completion");
    }

    [Fact]
    public async Task ValidXmltvWithNoVisibleProgrammesFallsBackToJsonForProviderChannels()
    {
        var now = DateTimeOffset.UtcNow;
        SetupChannelsForFallback(new LiveStreamInfo
        {
            StreamId = 1,
            Num = 1,
            Name = "Visible",
            EpgChannelId = "visible",
        });
        _client
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + $"<programme start=\"{XmltvTime(now.AddMinutes(-10))}\" stop=\"{XmltvTime(now.AddMinutes(20))}\" channel=\"unknown\"><title>Unmapped</title></programme>"
                + "</tv>");
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EpgListings
            {
                Listings =
                [
                    new EpgProgram
                    {
                        StartTimestamp = now.AddMinutes(-10).ToUnixTimeSeconds(),
                        StopTimestamp = now.AddMinutes(20).ToUnixTimeSeconds(),
                        Title = "RmFsbGJhY2s=",
                    },
                ],
            });

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);

        var document = XDocument.Parse(xml);
        var channelId = XtreamTunerHost.BuildChannelId(0, 1);
        document.Descendants("programme").Should().ContainSingle()
            .Which.Attribute("channel")!.Value.Should().Be(channelId);
        document.Descendants("programme").Single().Element("title")!.Value.Should().Be("Fallback");

        var m3u = LiveTvService.GenerateM3U(
            [new LiveStreamInfo { ProviderIndex = 0, StreamId = 1, Num = 1, Name = "Visible", EpgChannelId = "visible" }],
            Plugin.Instance.Configuration,
            catchupOnly: false,
            "http://127.0.0.1:8096",
            new Dictionary<int, string>());
        m3u.Should().Contain($"tvg-id=\"{channelId}\"");
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()),
            Times.Once,
            "a valid aggregate document with zero visible programmes keeps the provider-wide fallback");
    }

    [Fact]
    public async Task AProviderWithABrokenXmltvStillGetsTheJsonFallbackWhileAnotherProvidersGuideIsUnaffected()
    {
        // One provider's aggregate written count must not mask another provider's parse failure:
        // provider A's successful programmes padding out the total used to suppress the JSON
        // fallback that provider B's broken XMLTV still needed.
        var config = Plugin.Instance.Configuration;
        var providerA = config.Providers[0];
        var providerB = TestDataBuilder.CreateProviderConfig(baseUrl: "http://other.example.com");
        config.Providers.Add(providerB);

        var now = DateTimeOffset.UtcNow;
        var baseUrlA = providerA.BaseUrl;
        var baseUrlB = providerB.BaseUrl;

        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlA), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Num = 1, Name = "A", EpgChannelId = "a" } });
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlB), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Num = 1, Name = "B", EpgChannelId = "b" } });

        _client
            .Setup(c => c.GetXmltvAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlA), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + $"<programme start=\"{XmltvTime(now.AddMinutes(-30))}\" stop=\"{XmltvTime(now.AddMinutes(30))}\" channel=\"a\"><title>From A</title></programme>"
                + "</tv>");
        _client
            .Setup(c => c.GetXmltvAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlB), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + $"<programme start=\"{XmltvTime(now.AddMinutes(-30))}\" stop=\"{XmltvTime(now.AddMinutes(30))}\" channel=\"b\"><title>Never reached</title></programme>"
                + "<programme start=");
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlB), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EpgListings
            {
                Listings = new List<EpgProgram>
                {
                    new()
                    {
                        StartTimestamp = now.AddMinutes(-30).ToUnixTimeSeconds(),
                        StopTimestamp = now.AddMinutes(30).ToUnixTimeSeconds(),
                        Title = "RnJvbSBKU09O",
                        Description = string.Empty,
                    },
                },
            });

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);

        xml.Should().Contain("From A", "provider A's successful XMLTV pass-through must be unaffected by provider B's broken document");
        xml.Should().NotContain("Never reached", "the broken fragment's partial output must be discarded, not left dangling");
        xml.Should().Contain("From JSON", "provider B must still fall back to its JSON EPG even though provider A's programmes made the aggregate passthrough count non-zero");
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlA), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "provider A's XMLTV already succeeded, so it must not also be re-fetched through the JSON fallback");
    }

    [Fact]
    public async Task RuleFilteredProviderWithNoVisibleChannelsGetsNoXmltvRequest()
    {
        var config = Plugin.Instance.Configuration;
        var providerA = config.Providers[0];
        providerA.BaseUrl = "http://english.example.com";
        providerA.Username = "english-user";
        providerA.Password = "english-password";
        var providerB = TestDataBuilder.CreateProviderConfig(
            baseUrl: "http://german.example.com",
            username: "german-user",
            password: "german-password");
        config.Providers.Add(providerB);
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        config.EnableLiveChannelRules = true;
        config.PreferredLiveLanguages = [LiveChannelLanguagePreference.DE];

        var baseUrlA = providerA.BaseUrl;
        var baseUrlB = providerB.BaseUrl;
        _client
            .Setup(c => c.GetLiveCategoryAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == baseUrlA), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 10, CategoryName = "General" } });
        _client
            .Setup(c => c.GetLiveCategoryAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == baseUrlB), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 10, CategoryName = "DE" } });
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == baseUrlA), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo>
            {
                new() { StreamId = 1, Name = "EN: Hidden", CategoryId = 10, EpgChannelId = "a-en" },
            });
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == baseUrlB), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo>
            {
                new() { StreamId = 10, Name = "DE: Visible", CategoryId = 10, EpgChannelId = "b-de" },
            });

        var now = DateTimeOffset.UtcNow;
        _client
            .Setup(c => c.GetXmltvAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == baseUrlA), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + $"<programme start=\"{XmltvTime(now.AddMinutes(-30))}\" stop=\"{XmltvTime(now.AddMinutes(30))}\" channel=\"a-en\"><title>Hidden</title></programme>"
                + "</tv>");
        _client
            .Setup(c => c.GetXmltvAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == baseUrlB), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + $"<programme start=\"{XmltvTime(now.AddMinutes(-30))}\" stop=\"{XmltvTime(now.AddMinutes(30))}\" channel=\"b-de\"><title>Visible</title></programme>"
                + "</tv>");

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);

        xml.Should().Contain("<channel id=\"xtream_1_10\">")
            .And.NotContain("xtream_0_1")
            .And.Contain("Visible")
            .And.NotContain("Hidden");
        _client.Verify(
            c => c.GetXmltvAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == baseUrlA), It.IsAny<CancellationToken>()),
            Times.Never);
        _client.Verify(
            c => c.GetXmltvAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == baseUrlB), It.IsAny<CancellationToken>()),
            Times.Once);
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task XmltvFallbackRequestsOnlyRuleVisibleChannels()
    {
        var config = Plugin.Instance.Configuration;
        var provider = config.Providers[0];
        var baseUrl = provider.BaseUrl;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        config.EnableLiveChannelRules = true;
        config.PreferredLiveLanguages = [LiveChannelLanguagePreference.DE];

        _client
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 10, CategoryName = "General" } });
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo>
            {
                new() { StreamId = 1, Name = "DE: Visible", CategoryId = 10, EpgChannelId = "de" },
                new() { StreamId = 2, Name = "EN: Hidden", CategoryId = 10, EpgChannelId = "en" },
            });
        _client
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv><programme start=");
        var now = DateTimeOffset.UtcNow;
        _client
            .Setup(c => c.GetSimpleDataTableAsync(
                It.Is<ConnectionInfo>(connection => connection.BaseUrl == baseUrl),
                1,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EpgListings
            {
                Listings = new List<EpgProgram>
                {
                    new()
                    {
                        StartTimestamp = now.AddMinutes(-30).ToUnixTimeSeconds(),
                        StopTimestamp = now.AddMinutes(30).ToUnixTimeSeconds(),
                        Title = "VmlzaWJsZQ==",
                        Description = string.Empty,
                    },
                },
            });

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);

        xml.Should().Contain("<channel id=\"xtream_1\">")
            .And.NotContain("xtream_2")
            .And.Contain("Visible");
        _client.Verify(
            c => c.GetSimpleDataTableAsync(
                It.Is<ConnectionInfo>(connection => connection.BaseUrl == baseUrl),
                1,
                It.IsAny<CancellationToken>()),
            Times.Once);
        _client.Verify(
            c => c.GetSimpleDataTableAsync(
                It.Is<ConnectionInfo>(connection => connection.BaseUrl == baseUrl),
                2,
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task AggregateXmltvCallerCancellationDoesNotTriggerJsonFallback()
    {
        SetupChannelsForFallback(new LiveStreamInfo { StreamId = 1, Num = 1, Name = "A", EpgChannelId = "a" });
        using var cts = new CancellationTokenSource();
        _client
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns((ConnectionInfo _, CancellationToken _) =>
            {
                cts.Cancel();
                return Task.FromException<string?>(new OperationCanceledException(cts.Token));
            });

        var act = () => _liveTvService.GetXmltvEpgAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task AggregateXmltvFailureStillUsesJsonFallback()
    {
        SetupChannelsForFallback(new LiveStreamInfo { StreamId = 1, Num = 1, Name = "A", EpgChannelId = "a" });
        var now = DateTimeOffset.UtcNow;
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EpgListings
            {
                Listings =
                [
                    new EpgProgram
                    {
                        StartTimestamp = now.AddMinutes(-10).ToUnixTimeSeconds(),
                        StopTimestamp = now.AddMinutes(20).ToUnixTimeSeconds(),
                        Title = "UmVjb3ZlcmVk",
                    },
                ],
            });

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);

        xml.Should().Contain("Recovered");
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task JsonFallbackRequestCallerCancellationPropagatesWithoutReturningXml()
    {
        SetupChannelsForFallback(new LiveStreamInfo { StreamId = 1, Num = 1, Name = "A", EpgChannelId = "a" });
        using var cts = new CancellationTokenSource();
        var requestStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo _, int _, CancellationToken token) =>
            {
                requestStarted.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, token);
                return null;
            });

        var build = _liveTvService.GetXmltvEpgAsync(cts.Token);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await FluentActions.Awaiting(() => build).Should().ThrowAsync<OperationCanceledException>();
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task FallbackTransportCancellationWithLiveCallerTokenRemainsProviderLocalDegradation()
    {
        SetupChannelsForFallback(new LiveStreamInfo { StreamId = 1, Num = 1, Name = "A", EpgChannelId = "a" });
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("transport went away"));

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);

        XDocument.Parse(xml).Descendants("channel").Should().ContainSingle();
        XDocument.Parse(xml).Descendants("programme").Should().BeEmpty();
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task JsonFallbackSemaphoreWaitCancellationPropagatesWithoutStartingAnotherRequest()
    {
        SetupChannelsForFallback(
            new LiveStreamInfo { StreamId = 1, Num = 1, Name = "A", EpgChannelId = "a" },
            new LiveStreamInfo { StreamId = 2, Num = 2, Name = "B", EpgChannelId = "b" });
        Plugin.Instance.Configuration.EpgParallelism = 1;
        using var cts = new CancellationTokenSource();
        var firstRequestStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo _, int _, CancellationToken token) =>
            {
                firstRequestStarted.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, token);
                return null;
            });

        var build = _liveTvService.GetXmltvEpgAsync(cts.Token);
        await firstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await FluentActions.Awaiting(() => build).Should().ThrowAsync<OperationCanceledException>();
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task JsonFallbackCancelledBeforeSemaphoreRelease_DoesNotInvokeAnotherClient()
    {
        var channels = new List<LiveStreamInfo>
        {
            new() { StreamId = 1, Num = 1, Name = "A", EpgChannelId = "a" },
            new() { StreamId = 2, Num = 2, Name = "B", EpgChannelId = "b" },
        };
        SetupChannelsForFallback(channels.ToArray());
        var config = Plugin.Instance.Configuration;
        config.EpgParallelism = 1;
        using var cts = new CancellationTokenSource();
        using var completed = new ManualResetEventSlim();
        var first = new TaskCompletionSource<EpgListings?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((ConnectionInfo _, int _, CancellationToken token) =>
                token.IsCancellationRequested ? Task.FromCanceled<EpgListings?>(token) : first.Task);

        var method = typeof(LiveTvService).GetMethod("FetchEpgDataAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var history = new CatchupHistoryCollector(channels, config);
        var build = (Task<List<EpgProgram>>)method.Invoke(
            _liveTvService, [channels, history, config, (0L, long.MaxValue), false, false, cts.Token])!;
        _ = build.ContinueWith(
            _ => completed.Set(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        using var registration = cts.Token.Register(() =>
        {
            first.SetCanceled(cts.Token);
            if (!completed.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("The fallback build did not finish during cancellation.");
            }
        });

        cts.Cancel();
        await FluentActions.Awaiting(() => build).Should().ThrowAsync<OperationCanceledException>();
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private void SetupChannelsForFallback(params LiveStreamInfo[] channels)
    {
        Plugin.Instance.Configuration.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        Plugin.Instance.Configuration.EnableCatchup = false;
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channels.ToList());
        _client
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
    }
}
