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
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Configuration;
using Jellyfin.Xtream.Library.Service;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public class ExternalXmltvAggregatorTests
{
    private const string ValidXml = """
        <?xml version="1.0"?>
        <tv>
          <channel id="external"><display-name>Channel</display-name></channel>
          <programme start="20261213101606 +0100" stop="20261213111606 +0100" channel="external">
            <title>Programme</title>
          </programme>
        </tv>
        """;

    [Fact]
    public async Task ProcessExternalSourcesAsync_ReplaysValidatedContentWhenRefreshIsSkipped()
    {
        using var context = new TestContext((HttpStatusCode.OK, ValidXml));
        var source = CreateSource();

        var fetched = await context.Aggregator.ProcessExternalSourcesAsync(
            new List<ExternalXmltvSource> { source },
            new List<LiveStreamInfo>(),
            new List<ProviderConfig>(),
            CancellationToken.None);
        var skipped = await context.Aggregator.ProcessExternalSourcesAsync(
            new List<ExternalXmltvSource> { source },
            new List<LiveStreamInfo>(),
            new List<ProviderConfig>(),
            CancellationToken.None);

        Assert.Single(fetched);
        Assert.Single(skipped);
        Assert.Equal(ValidXml, File.ReadAllText(skipped[0].CacheEntry.Path));
        Assert.Single(context.RequestUris);
    }

    [Fact]
    public async Task ProcessExternalSourcesAsync_FutureValidatedTimeTriggersRefreshAndFreshResultIsReused()
    {
        using var context = new TestContext((HttpStatusCode.OK, ValidXml), (HttpStatusCode.OK, ValidXml));
        var source = CreateSource();
        await context.Aggregator.ProcessExternalSourcesAsync([source], [], [], CancellationToken.None);
        context.SetCachedDocumentsTime(DateTime.UtcNow.AddDays(1));

        var refreshed = await context.Aggregator.ProcessExternalSourcesAsync([source], [], [], CancellationToken.None);
        var fresh = await context.Aggregator.ProcessExternalSourcesAsync([source], [], [], CancellationToken.None);

        Assert.Single(refreshed);
        Assert.Single(fresh);
        Assert.Equal(2, context.RequestUris.Count);
    }

    [Fact]
    public async Task ProcessExternalSourcesAsync_ReplaysLastGoodContentWhenRefreshFails()
    {
        using var context = new TestContext(
            (HttpStatusCode.OK, ValidXml),
            (HttpStatusCode.ServiceUnavailable, "temporary failure"));
        var source = CreateSource();
        source.RefreshIntervalHours = 1;

        await context.Aggregator.ProcessExternalSourcesAsync(
            new List<ExternalXmltvSource> { source },
            new List<LiveStreamInfo>(),
            new List<ProviderConfig>(),
            CancellationToken.None);
        context.ExpireCachedDocuments();
        var refreshed = await context.Aggregator.ProcessExternalSourcesAsync(
            new List<ExternalXmltvSource> { source },
            new List<LiveStreamInfo>(),
            new List<ProviderConfig>(),
            CancellationToken.None);

        Assert.Single(refreshed);
        Assert.Equal(ValidXml, File.ReadAllText(refreshed[0].CacheEntry.Path));
        Assert.Equal(2, context.RequestUris.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessExternalSourcesAsync_RevalidatesExistingAutoMappingsIncludingOnFailedRefresh(bool autoMatch)
    {
        using var context = new TestContext(
            (HttpStatusCode.OK, ValidXml),
            (HttpStatusCode.ServiceUnavailable, "temporary failure"));
        var source = CreateSource();
        source.RefreshIntervalHours = 1;
        source.EnableAutoMatch = autoMatch;
        var manual = new ExternalChannelMapping { ExternalChannelId = "other", ProviderId = "p", StreamId = 7, IsManual = true };
        var oldAutomatic = new ExternalChannelMapping { ExternalChannelId = "external", ProviderId = "p", StreamId = 999 };
        source.ChannelMappings.Add(manual);
        source.ChannelMappings.Add(oldAutomatic);
        var channels = new List<LiveStreamInfo> { new() { ProviderIndex = 0, StreamId = 1, Name = "Channel" } };
        var providers = new List<ProviderConfig> { new() { ProviderId = "p" } };

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await context.Aggregator.ProcessExternalSourcesAsync([source], channels, providers, CancellationToken.None);

            Assert.Single(result);
            Assert.Contains(manual, source.ChannelMappings);
            Assert.DoesNotContain(source.ChannelMappings, mapping => mapping.StreamId == 999);
            if (autoMatch)
            {
                Assert.Contains(source.ChannelMappings, mapping => mapping.ExternalChannelId == "external" && mapping.StreamId == 1);
            }
            else
            {
                Assert.Contains(source.AmbiguousMappings, mapping => mapping.ExternalChannelId == "external");
            }

            source.ChannelMappings.RemoveAll(mapping => !mapping.IsManual);
            source.ChannelMappings.Add(oldAutomatic);
            context.ExpireCachedDocuments();
        }
    }

    [Fact]
    public async Task ProcessExternalSourcesAsync_InvalidRefreshPreservesLastGoodDocument()
    {
        using var context = new TestContext(
            (HttpStatusCode.OK, ValidXml),
            (HttpStatusCode.OK, "<not-tv />"));
        var source = CreateSource();
        source.RefreshIntervalHours = 1;

        await context.Aggregator.ProcessExternalSourcesAsync(
            new List<ExternalXmltvSource> { source },
            new List<LiveStreamInfo>(),
            new List<ProviderConfig>(),
            CancellationToken.None);
        context.ExpireCachedDocuments();
        var refreshed = await context.Aggregator.ProcessExternalSourcesAsync(
            new List<ExternalXmltvSource> { source },
            new List<LiveStreamInfo>(),
            new List<ProviderConfig>(),
            CancellationToken.None);

        Assert.Single(refreshed);
        Assert.Equal(ValidXml, File.ReadAllText(refreshed[0].CacheEntry.Path));
        Assert.Equal(2, context.RequestUris.Count);
    }

    [Theory]
    [InlineData("<tv />")]
    [InlineData("<tv><channel id=\"unusable\" /></tv>")]
    public async Task ProcessExternalSourcesAsync_ZeroUsableChannelsPreservesLastGoodDocument(string emptyFeed)
    {
        using var context = new TestContext(
            (HttpStatusCode.OK, ValidXml),
            (HttpStatusCode.OK, emptyFeed));
        var source = CreateSource();
        source.RefreshIntervalHours = 1;

        await context.Aggregator.ProcessExternalSourcesAsync(
            new List<ExternalXmltvSource> { source },
            new List<LiveStreamInfo>(),
            new List<ProviderConfig>(),
            CancellationToken.None);
        context.ExpireCachedDocuments();
        var refreshed = await context.Aggregator.ProcessExternalSourcesAsync(
            new List<ExternalXmltvSource> { source },
            new List<LiveStreamInfo>(),
            new List<ProviderConfig>(),
            CancellationToken.None);

        Assert.Single(refreshed);
        Assert.Equal(ValidXml, File.ReadAllText(refreshed[0].CacheEntry.Path));
        Assert.Equal(2, context.RequestUris.Count);
    }

    [Fact]
    public async Task ProcessExternalSourcesAsync_DoesNotCacheInvalidXmlAsLastGood()
    {
        using var context = new TestContext(
            (HttpStatusCode.OK, "<not-tv />"),
            (HttpStatusCode.ServiceUnavailable, "temporary failure"));
        var source = CreateSource();

        var invalid = await context.Aggregator.ProcessExternalSourcesAsync(
            new List<ExternalXmltvSource> { source },
            new List<LiveStreamInfo>(),
            new List<ProviderConfig>(),
            CancellationToken.None);
        var failedRefresh = await context.Aggregator.ProcessExternalSourcesAsync(
            new List<ExternalXmltvSource> { source },
            new List<LiveStreamInfo>(),
            new List<ProviderConfig>(),
            CancellationToken.None);

        Assert.Empty(invalid);
        Assert.Empty(failedRefresh);
        Assert.Equal(2, context.RequestUris.Count);
    }

    [Fact]
    public async Task ProcessExternalSourcesAsync_ChangedUrlDoesNotReusePriorSourceData()
    {
        using var context = new TestContext(
            (HttpStatusCode.OK, ValidXml),
            (HttpStatusCode.OK, ValidXml.Replace("Programme", "Updated", StringComparison.Ordinal)));
        var source = CreateSource();

        await context.Aggregator.ProcessExternalSourcesAsync(
            new List<ExternalXmltvSource> { source },
            new List<LiveStreamInfo>(),
            new List<ProviderConfig>(),
            CancellationToken.None);
        source.SourceUrl = "https://new.example/guide.xml";
        var changed = await context.Aggregator.ProcessExternalSourcesAsync(
            new List<ExternalXmltvSource> { source },
            new List<LiveStreamInfo>(),
            new List<ProviderConfig>(),
            CancellationToken.None);

        Assert.Single(changed);
        Assert.Contains("Updated", File.ReadAllText(changed[0].CacheEntry.Path), StringComparison.Ordinal);
        Assert.Equal("https://new.example/guide.xml", context.RequestUris[1]);
    }

    [Fact]
    public async Task ProcessExternalSourcesAsync_RemovingSourcePurgesItsCachedData()
    {
        using var context = new TestContext(
            (HttpStatusCode.OK, ValidXml),
            (HttpStatusCode.OK, ValidXml.Replace("Programme", "After removal", StringComparison.Ordinal)));
        var source = CreateSource();

        await context.Aggregator.ProcessExternalSourcesAsync(
            new List<ExternalXmltvSource> { source },
            new List<LiveStreamInfo>(),
            new List<ProviderConfig>(),
            CancellationToken.None);
        var removed = await context.Aggregator.ProcessExternalSourcesAsync(
            new List<ExternalXmltvSource>(),
            new List<LiveStreamInfo>(),
            new List<ProviderConfig>(),
            CancellationToken.None);
        var readded = await context.Aggregator.ProcessExternalSourcesAsync(
            new List<ExternalXmltvSource> { source },
            new List<LiveStreamInfo>(),
            new List<ProviderConfig>(),
            CancellationToken.None);

        Assert.Empty(removed);
        Assert.Single(readded);
        Assert.Contains("After removal", File.ReadAllText(readded[0].CacheEntry.Path), StringComparison.Ordinal);
        Assert.Equal(2, context.RequestUris.Count);
    }

    [Fact]
    public async Task ProcessExternalSourcesAsync_RestoresLastGoodDocumentAfterRestart()
    {
        var cacheRoot = CreateCacheRoot();
        try
        {
            var source = CreateSource();
            using (var initial = new TestContext(cacheRoot, (HttpStatusCode.OK, ValidXml)))
            {
                var stored = await initial.Aggregator.ProcessExternalSourcesAsync(
                    new List<ExternalXmltvSource> { source },
                    new List<LiveStreamInfo>(),
                    new List<ProviderConfig>(),
                    CancellationToken.None);
                Assert.Single(stored);
            }

            source.RefreshIntervalHours = 24;
            using var afterRestart = new TestContext(cacheRoot, (HttpStatusCode.ServiceUnavailable, "temporary failure"));
            var restored = await afterRestart.Aggregator.ProcessExternalSourcesAsync(
                new List<ExternalXmltvSource> { source },
                new List<LiveStreamInfo>(),
                new List<ProviderConfig>(),
                CancellationToken.None);

            Assert.Single(restored);
            Assert.Equal(ValidXml, File.ReadAllText(restored[0].CacheEntry.Path));
            Assert.Empty(afterRestart.RequestUris);
            Assert.DoesNotContain("example.test", Path.GetFileName(restored[0].CacheEntry.Path), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(cacheRoot))
            {
                Directory.Delete(cacheRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CacheStore_StagingQuotaPreservesActiveFileAndReclaimsAbandonedFile()
        {
            var cacheRoot = CreateCacheRoot();
            using var cacheStore = new ExternalXmltvCacheStore(
                cacheRoot,
                NullLogger<ExternalXmltvCacheStore>.Instance);
            ExternalXmltvStagingLease? activeLease = null;
            try
            {
                activeLease = await cacheStore.CreateStagingFileAsync(CancellationToken.None);
                await File.WriteAllTextAsync(activeLease.Path, "<tv />");

                await cacheStore.PruneAsync(
                    Array.Empty<ExternalXmltvSource>(),
                    CancellationToken.None);

                Assert.True(File.Exists(activeLease.Path));
                await Assert.ThrowsAsync<IOException>(
                    () => cacheStore.CreateStagingFileAsync(CancellationToken.None));

                var abandonedPath = activeLease.Path;
                activeLease.Dispose();
                var replacementLease = await cacheStore.CreateStagingFileAsync(CancellationToken.None);
                try
                {
                    Assert.False(File.Exists(abandonedPath));
                }
                finally
                {
                    cacheStore.DeleteStagingFile(replacementLease);
                }
            }
            finally
            {
                if (activeLease != null)
                {
                    cacheStore.DeleteStagingFile(activeLease);
                }

                cacheStore.Dispose();
                if (Directory.Exists(cacheRoot))
                {
                    Directory.Delete(cacheRoot, recursive: true);
                }
            }
        }

    [Theory]
    [InlineData("20261213101606 +0100", "20261213111606 +0100", "20261213101606 +0100", "20261213111606 +0100")]
    [InlineData("20261213101606", "20261213111606", "20261213101606 +0000", "20261213111606 +0000")]
    public void AppendExternalProgrammes_ParsesStandardXmltvTimestamps(
        string start,
        string stop,
        string expectedStart,
        string expectedStop)
    {
        using var context = new TestContext();
        var aggregator = context.Aggregator;
        var source = CreateSource();
        source.ChannelMappings.Add(new ExternalChannelMapping
        {
            ExternalChannelId = "external",
            ProviderId = "provider",
            StreamId = 7
        });
        var xml = $"""
            <tv>
              <programme start="{start}" stop="{stop}" channel="external"><title>Programme</title></programme>
            </tv>
            """;
        var builder = new StringBuilder();

        aggregator.AppendExternalProgrammes(
            builder,
            xml,
            source,
            new List<LiveStreamInfo> { new() { ProviderIndex = 0, StreamId = 7 } },
            new List<ProviderConfig> { new() { ProviderId = "provider" } },
            (long.MinValue, long.MaxValue));

        Assert.Contains($"start=\"{expectedStart}\"", builder.ToString(), StringComparison.Ordinal);
        Assert.Contains($"stop=\"{expectedStop}\"", builder.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AppendExternalProgrammes_RejectsTimestampsWithoutAllFourteenDateDigits()
    {
        using var context = new TestContext();
        var aggregator = context.Aggregator;
        var source = CreateSource();
        source.ChannelMappings.Add(new ExternalChannelMapping
        {
            ExternalChannelId = "external",
            ProviderId = "provider",
            StreamId = 7
        });
        var builder = new StringBuilder();

        aggregator.AppendExternalProgrammes(
            builder,
            """<tv><programme start="2026121310160 +0100" stop="20261213111606 +0100" channel="external"><title>Programme</title></programme></tv>""",
            source,
            new List<LiveStreamInfo> { new() { ProviderIndex = 0, StreamId = 7 } },
            new List<ProviderConfig> { new() { ProviderId = "provider" } },
            (long.MinValue, long.MaxValue));

        Assert.Empty(builder.ToString());
    }

    [Theory]
    [InlineData("20261213110000 +0000", "20261213120000 +0000", true)]
    [InlineData("20261213120000 +0000", "20261213120000 +0000", false)]
    [InlineData("20261213120000 +0000", "20261213110000 +0000", false)]
    [InlineData("20261213120000 +0200", "20261213113000 +0000", true)]
    [InlineData("20261213120000 +0000", "20261213123000 +0200", false)]
    [InlineData("", "20261213120000 +0000", false)]
    [InlineData("20261213110000 +0000", "", false)]
    public void AppendExternalProgrammes_RequiresPositiveElapsedTime(string start, string stop, bool expected)
    {
        using var context = new TestContext();
        var source = CreateSource();
        source.ChannelMappings.Add(new ExternalChannelMapping
        {
            ExternalChannelId = "external",
            ProviderId = "provider",
            StreamId = 7,
        });
        var builder = new StringBuilder();
        var xml = $"""<tv><programme start="{start}" stop="{stop}" channel="external"><title>Programme</title></programme></tv>""";

        context.Aggregator.AppendExternalProgrammes(
            builder,
            xml,
            source,
            [new LiveStreamInfo { ProviderIndex = 0, StreamId = 7 }],
            [new ProviderConfig { ProviderId = "provider" }],
            (long.MinValue, long.MaxValue));

        Assert.Equal(expected, builder.Length > 0);
    }

    [Fact]
    public void AppendExternalProgrammes_EmitsOnlyValidIntervalsAndKeepsWindowBoundaries()
    {
        using var context = new TestContext();
        var source = CreateSource();
        source.ChannelMappings.Add(new ExternalChannelMapping
        {
            ExternalChannelId = "external",
            ProviderId = "provider",
            StreamId = 7,
        });
        var builder = new StringBuilder();
        const string xml = """
            <tv>
              <programme start="20261213090000 +0000" stop="20261213100000 +0000" channel="external"><title>Ends at window start</title></programme>
              <programme start="20261213103000 +0000" stop="20261213103000 +0000" channel="external"><title>Zero length</title></programme>
              <programme start="20261213110000 +0000" stop="20261213103000 +0000" channel="external"><title>Reverse</title></programme>
              <programme start="20261213100000 +0000" stop="20261213110000 +0000" channel="external"><title>Starts at window start</title></programme>
              <programme start="20261213110000 +0000" stop="20261213120000 +0000" channel="external"><title>Ends at window end</title></programme>
              <programme start="20261213120000 +0000" stop="20261213130000 +0000" channel="external"><title>Starts at window end</title></programme>
            </tv>
            """;
        var windowStart = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var windowEnd = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

        context.Aggregator.AppendExternalProgrammes(
            builder,
            xml,
            source,
            [new LiveStreamInfo { ProviderIndex = 0, StreamId = 7 }],
            [new ProviderConfig { ProviderId = "provider" }],
            (windowStart, windowEnd));

        var result = builder.ToString();
        Assert.Contains("Starts at window start", result, StringComparison.Ordinal);
        Assert.Contains("Ends at window end", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Ends at window start", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Starts at window end", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Zero length", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Reverse", result, StringComparison.Ordinal);
    }

    [Fact]
    public void AppendExternalProgrammes_ExcludesDuplicateProviderIdentities()
    {
        using var context = new TestContext();
        var source = CreateSource();
        source.ChannelMappings.Add(new ExternalChannelMapping
        {
            ExternalChannelId = "external",
            ProviderId = "duplicate",
            StreamId = 7
        });
        var builder = new StringBuilder();

        context.Aggregator.AppendExternalProgrammes(
            builder,
            ValidXml,
            source,
            new List<LiveStreamInfo> { new() { ProviderIndex = 0, StreamId = 7 } },
            new List<ProviderConfig>
            {
                new() { ProviderId = "duplicate" },
                new() { ProviderId = "duplicate" }
            },
            (long.MinValue, long.MaxValue));

        Assert.Empty(builder.ToString());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void AppendExternalProgrammes_ExcludesInvalidProviderIndexes(int providerIndex)
    {
        using var context = new TestContext();
        var source = CreateSource();
        source.ChannelMappings.Add(new ExternalChannelMapping
        {
            ExternalChannelId = "external",
            ProviderId = "provider",
            StreamId = 7
        });
        var builder = new StringBuilder();

        context.Aggregator.AppendExternalProgrammes(
            builder,
            ValidXml,
            source,
            new List<LiveStreamInfo> { new() { ProviderIndex = providerIndex, StreamId = 7 } },
            new List<ProviderConfig> { new() { ProviderId = "provider" } },
            (long.MinValue, long.MaxValue));

        Assert.Empty(builder.ToString());
    }

    [Fact]
    public async Task ProcessExternalSourcesAsync_PropagatesCancellationSwallowedByFetcher()
    {
        using var handler = new BlockingHttpMessageHandler();
        using var client = new HttpClient(handler);
        var cacheRoot = CreateCacheRoot();
        var cacheStore = new ExternalXmltvCacheStore(cacheRoot, NullLogger<ExternalXmltvCacheStore>.Instance);
        var aggregator = CreateAggregator(client, cacheStore);
        using var cancellation = new CancellationTokenSource();
        var process = aggregator.ProcessExternalSourcesAsync(
            new List<ExternalXmltvSource> { CreateSource() },
            new List<LiveStreamInfo>(),
            new List<ProviderConfig>(),
            cancellation.Token);

        cancellation.Cancel();

        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => process);
        }
        finally
        {
            aggregator.Dispose();
            cacheStore.Dispose();
            if (Directory.Exists(cacheRoot))
            {
                Directory.Delete(cacheRoot, recursive: true);
            }
        }
    }

    private static ExternalXmltvSource CreateSource()
    {
        return new ExternalXmltvSource
        {
            SourceId = "source-id",
            SourceUrl = "https://example.test/guide.xml",
            EnableAutoMatch = false
        };
    }

    private static ExternalXmltvAggregator CreateAggregator(HttpClient httpClient, ExternalXmltvCacheStore cacheStore)
    {
        var fetcher = new ExternalXmltvFetcher(NullLogger<ExternalXmltvFetcher>.Instance, httpClient);
        var parser = new ExternalXmltvParser(NullLogger<ExternalXmltvParser>.Instance);
        return new ExternalXmltvAggregator(fetcher, parser, cacheStore, NullLogger<ExternalXmltvAggregator>.Instance);
    }

    private static string CreateCacheRoot()
    {
        return Path.Combine(Directory.GetCurrentDirectory(), ".external-xmltv-test-" + Guid.NewGuid().ToString("N"));
    }

    private sealed class TestContext : IDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly string _cacheRoot;
        private readonly bool _ownsCacheRoot;
        private readonly ExternalXmltvCacheStore _cacheStore;

        public TestContext(params (HttpStatusCode StatusCode, string Content)[] responses)
            : this(CreateCacheRoot(), true, responses)
        {
        }

        public TestContext(string cacheRoot, params (HttpStatusCode StatusCode, string Content)[] responses)
            : this(cacheRoot, false, responses)
        {
        }

        private TestContext(
            string cacheRoot,
            bool ownsCacheRoot,
            params (HttpStatusCode StatusCode, string Content)[] responses)
        {
            var handler = new QueueHttpMessageHandler(responses);
            _httpClient = new HttpClient(handler);
            _cacheRoot = cacheRoot;
            _ownsCacheRoot = ownsCacheRoot;
            _cacheStore = new ExternalXmltvCacheStore(_cacheRoot, NullLogger<ExternalXmltvCacheStore>.Instance);
            Aggregator = CreateAggregator(_httpClient, _cacheStore);
            RequestUris = handler.RequestUris;
        }

        public ExternalXmltvAggregator Aggregator { get; }

        public List<string> RequestUris { get; }

        public void ExpireCachedDocuments()
            => SetCachedDocumentsTime(DateTime.UtcNow.AddHours(-2));

        public void SetCachedDocumentsTime(DateTime time)
        {
            foreach (var path in Directory.EnumerateFiles(_cacheRoot, "*.xmltv"))
            {
                File.SetLastWriteTimeUtc(path, time);
            }
        }

        public void Dispose()
        {
            _httpClient.Dispose();
            Aggregator.Dispose();
            _cacheStore.Dispose();
            if (_ownsCacheRoot && Directory.Exists(_cacheRoot))
            {
                Directory.Delete(_cacheRoot, recursive: true);
            }
        }
    }

    private sealed class QueueHttpMessageHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode StatusCode, string Content)> _responses;

        public QueueHttpMessageHandler(params (HttpStatusCode StatusCode, string Content)[] responses)
        {
            _responses = new Queue<(HttpStatusCode StatusCode, string Content)>(responses);
        }

        public List<string> RequestUris { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri!.AbsoluteUri);
            var (statusCode, content) = _responses.Dequeue();
            return Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/xml")
            });
        }
    }

    private sealed class BlockingHttpMessageHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
