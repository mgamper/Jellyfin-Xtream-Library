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
using System.Linq;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Configuration;
using Jellyfin.Xtream.Library.Service;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

/// <summary>
/// Tests for ExternalXmltvParser.
/// </summary>
public class ExternalXmltvParserTests
{
    private readonly ExternalXmltvParser _parser;

    public ExternalXmltvParserTests()
    {
        var loggerFactory = new MockLoggerFactory();
        _parser = new ExternalXmltvParser(loggerFactory.CreateLogger<ExternalXmltvParser>());
    }

    /// <summary>
    /// Helper method to create provider configurations for testing.
    /// </summary>
    private static List<ProviderConfig> CreateProviderConfigs()
    {
        return new List<ProviderConfig>
        {
            new ProviderConfig { ProviderId = "provider-0", Name = "Provider_0", BaseUrl = "http://provider0.com" },
            new ProviderConfig { ProviderId = "provider-1", Name = "Provider_1", BaseUrl = "http://provider1.com" },
            new ProviderConfig { ProviderId = "provider-2", Name = "Provider_2", BaseUrl = "http://provider2.com" },
        };
    }

    private class MockLoggerFactory
    {
        public ILogger<T> CreateLogger<T>()
        {
            return new MockLogger<T>();
        }
    }

    private class MockLogger<T> : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => false;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
        }
    }

    private const string SampleXmltvWithChannels = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<tv>
  <channel id=""channel1"">
    <display-name lang=""en"">Sky Sports</display-name>
    <icon src=""http://example.com/sky.png"" />
  </channel>
  <channel id=""channel2"">
    <display-name lang=""en"">DAZN</display-name>
    <display-name lang=""de"">DAZN DE</display-name>
  </channel>
  <channel id=""channel3"">
    <display-name>Unknown Channel</display-name>
  </channel>
  <programme start=""20261213101606 +0100"" stop=""20261213111606 +0100"" channel=""channel1"">
    <title>Test Programme</title>
  </programme>
</tv>";

    private const string InvalidXmltvNoRoot = @"<?xml version=""1.0""?>
<invalid>
  <notTV />
</invalid>";

    [Fact]
    public void ParseXmltvChannels_WithValidXmlAndChannels_ReturnsChannels()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com" };

        var result = _parser.ParseXmltvChannels(SampleXmltvWithChannels, source);

        Assert.Equal(3, result.Count);
        Assert.Equal("channel1", result[0].ChannelId);
        Assert.Contains("Sky Sports", result[0].DisplayNames);
        Assert.Equal("http://example.com/sky.png", result[0].IconUrl);
        Assert.Equal("channel2", result[1].ChannelId);
        Assert.Contains("DAZN", result[1].DisplayNames);
        Assert.Contains("DAZN DE", result[1].DisplayNames);
        Assert.Null(source.LastParseError);
        Assert.NotEqual(DateTime.MinValue, source.LastParseUtc);
    }

    [Fact]
    public void ParseXmltvChannels_WithInvalidXml_StoresErrorAndReturnsEmpty()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com" };

        var result = _parser.ParseXmltvChannels(InvalidXmltvNoRoot, source);

        Assert.Empty(result);
        Assert.NotNull(source.LastParseError);
        Assert.Contains("Root element", source.LastParseError);
    }

    [Fact]
    public void MatchChannels_WithPerfectNameMatch_CreatesMapping()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com" };
        var xmltvChannels = new List<XmltvChannel>
        {
            new() { ChannelId = "ch1", DisplayNames = new List<string> { "Sky Sports" } },
        };

        var xtreamChannels = new List<LiveStreamInfo>
        {
            new()
            {
                ProviderIndex = 0,
                StreamId = 100,
                Name = "Sky Sports",
                CategoryId = 1,
                IsAdult = false,
            },
        };

        _parser.MatchChannels(xmltvChannels, xtreamChannels, source, CreateProviderConfigs());

        Assert.Single(source.ChannelMappings);
        Assert.Equal("ch1", source.ChannelMappings[0].ExternalChannelId);
        Assert.Equal("provider-0", source.ChannelMappings[0].ProviderId);
        Assert.Equal(100, source.ChannelMappings[0].StreamId);
        Assert.Empty(source.AmbiguousMappings);
        Assert.Empty(source.UnmappedChannelIds);
    }

    [Fact]
    public void MatchChannels_WithNormalizedNameMatch_CreatesMapping()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com" };
        var xmltvChannels = new List<XmltvChannel>
        {
            new() { ChannelId = "ch1", DisplayNames = new List<string> { "SKY SPORTS" } }, // Uppercase
        };

        var xtreamChannels = new List<LiveStreamInfo>
        {
            new()
            {
                ProviderIndex = 0,
                StreamId = 100,
                Name = "Sky Sports", // Mixed case
                CategoryId = 1,
                IsAdult = false,
            },
        };

        _parser.MatchChannels(xmltvChannels, xtreamChannels, source, CreateProviderConfigs());

        Assert.Single(source.ChannelMappings);
    }

    [Fact]
    public void MatchChannels_WithPrefixMatch_CreatesMapping()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com" };
        var xmltvChannels = new List<XmltvChannel>
        {
            new() { ChannelId = "ch1", DisplayNames = new List<string> { "Sky Sports Premier League" } },
        };

        var xtreamChannels = new List<LiveStreamInfo>
        {
            new()
            {
                ProviderIndex = 0,
                StreamId = 100,
                Name = "Sky Sports",
                CategoryId = 1,
                IsAdult = false,
            },
        };

        _parser.MatchChannels(xmltvChannels, xtreamChannels, source, CreateProviderConfigs());

        Assert.Single(source.ChannelMappings);
    }

    [Fact]
    public void MatchChannels_WithMultipleCandidates_FlagsAsAmbiguous()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com" };
        var xmltvChannels = new List<XmltvChannel>
        {
            new() { ChannelId = "ch1", DisplayNames = new List<string> { "Sky Sports" } },
        };

        var xtreamChannels = new List<LiveStreamInfo>
        {
            new()
            {
                ProviderIndex = 0,
                StreamId = 100,
                Name = "Sky Sports",
                CategoryId = 1,
                IsAdult = false,
            },
            new()
            {
                ProviderIndex = 1,
                StreamId = 200,
                Name = "Sky Sports",
                CategoryId = 1,
                IsAdult = false,
            },
        };

        _parser.MatchChannels(xmltvChannels, xtreamChannels, source, CreateProviderConfigs());

        Assert.Empty(source.ChannelMappings);
        Assert.Single(source.AmbiguousMappings);
        Assert.Equal("ch1", source.AmbiguousMappings[0].ExternalChannelId);
        Assert.Equal(2, source.AmbiguousMappings[0].Candidates.Count);
    }

    [Fact]
    public void MatchChannels_WithNoMatch_FlagsAsUnmapped()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com" };
        var xmltvChannels = new List<XmltvChannel>
        {
            new() { ChannelId = "ch1", DisplayNames = new List<string> { "Unknown Channel XYZ" } },
        };

        var xtreamChannels = new List<LiveStreamInfo>
        {
            new()
            {
                ProviderIndex = 0,
                StreamId = 100,
                Name = "Sky Sports",
                CategoryId = 1,
                IsAdult = false,
            },
        };

        _parser.MatchChannels(xmltvChannels, xtreamChannels, source, CreateProviderConfigs());

        Assert.Empty(source.ChannelMappings);
        Assert.Empty(source.AmbiguousMappings);
        Assert.Single(source.UnmappedChannelIds);
        Assert.Equal("ch1", source.UnmappedChannelIds[0]);
    }

    [Fact]
    public void MatchChannels_SkipsAlreadyMappedChannels()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com" };
        source.ChannelMappings.Add(new ExternalChannelMapping
        {
            ExternalChannelId = "ch1",
            ProviderId = "provider-0",
            StreamId = 100,
        });

        var xmltvChannels = new List<XmltvChannel>
        {
            new() { ChannelId = "ch1", DisplayNames = new List<string> { "Sky Sports" } },
        };

        var xtreamChannels = new List<LiveStreamInfo>
        {
            new()
            {
                ProviderIndex = 0,
                StreamId = 100,
                Name = "Sky Sports",
                CategoryId = 1,
                IsAdult = false,
            },
        };

        _parser.MatchChannels(xmltvChannels, xtreamChannels, source, CreateProviderConfigs());

        Assert.Single(source.ChannelMappings);
    }

    [Fact]
    public void MatchChannels_ClearsAmbiguousAndUnmappedOnEachRun()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com" };
        source.AmbiguousMappings.Add(new ExternalAmbiguousMapping
        {
            ExternalChannelId = "old-ambiguous",
            Candidates = new List<ExternalChannelMapping>(),
        });
        source.UnmappedChannelIds.Add("old-unmapped");

        var xmltvChannels = new List<XmltvChannel>
        {
            new() { ChannelId = "ch1", DisplayNames = new List<string> { "Sky Sports" } },
        };

        var xtreamChannels = new List<LiveStreamInfo>
        {
            new()
            {
                ProviderIndex = 0,
                StreamId = 100,
                Name = "Sky Sports",
                CategoryId = 1,
                IsAdult = false,
            },
        };

        _parser.MatchChannels(xmltvChannels, xtreamChannels, source, CreateProviderConfigs());

        Assert.Empty(source.AmbiguousMappings);
        Assert.Empty(source.UnmappedChannelIds);
        Assert.Single(source.ChannelMappings);
    }
}
