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
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Configuration;
using Jellyfin.Xtream.Library.Service;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

/// <summary>
/// Security tests for ExternalXmltvFetcher covering R-14, R-15, R-16.
/// R-14: Compressed size limits (50 MB max)
/// R-15: Decompression bomb detection (100:1 compression ratio limit)
/// R-16: GZIP header validation.
/// </summary>
public class ExternalXmltvFetcherTests
{
    private readonly Mock<ILogger<ExternalXmltvFetcher>> _loggerMock;

    public ExternalXmltvFetcherTests()
    {
        _loggerMock = new Mock<ILogger<ExternalXmltvFetcher>>();
    }

    private ExternalXmltvFetcher CreateFetcher(HttpClient? httpClient = null)
    {
        return new ExternalXmltvFetcher(_loggerMock.Object, httpClient);
    }

    private static byte[] CreateGzipContent(string content, bool truncate = false, int truncateToBytes = 0)
    {
        using var memoryStream = new MemoryStream();
        using (var gzipStream = new GZipStream(memoryStream, CompressionMode.Compress, leaveOpen: true))
        {
            var contentBytes = Encoding.UTF8.GetBytes(content);
            gzipStream.Write(contentBytes, 0, contentBytes.Length);
        }

        var compressedBytes = memoryStream.ToArray();
        if (truncate && truncateToBytes > 0 && truncateToBytes < compressedBytes.Length)
        {
            Array.Resize(ref compressedBytes, truncateToBytes);
        }

        return compressedBytes;
    }

    private static byte[] CreateDecompressedBombPayload(long decompressedTargetBytes)
    {
        var payload = new StringBuilder();
        const string xmlHeader = "<?xml version=\"1.0\"?><tv>";
        const string xmlFooter = "</tv>";
        payload.Append(xmlHeader);

        long currentSize = xmlHeader.Length + xmlFooter.Length;
        var channelTemplate = "<channel id=\"ch{0}\"><display-name>Test Channel {0}</display-name></channel>";

        int channelNumber = 0;
        while (currentSize < decompressedTargetBytes)
        {
            var channel = string.Format(channelTemplate, channelNumber++);
            payload.Append(channel);
            currentSize += channel.Length;
        }

        payload.Append(xmlFooter);
        return Encoding.UTF8.GetBytes(payload.ToString());
    }

    private HttpClient CreateMockHttpClient(byte[] responseContent, long? contentLength = null, string? contentType = null, bool gzip = false)
    {
        var mockHandler = new MockHttpMessageHandler(responseContent, contentLength, contentType, gzip);
        return new HttpClient(mockHandler);
    }

    private class MockHttpMessageHandler : HttpMessageHandler
    {
        private readonly byte[] _responseContent;
        private readonly long? _contentLength;
        private readonly string? _contentType;
        private readonly bool _shouldCompress;

        public MockHttpMessageHandler(byte[] responseContent, long? contentLength = null, string? contentType = null, bool shouldCompress = false)
        {
            _responseContent = responseContent;
            _contentLength = contentLength ?? responseContent.Length;
            _contentType = contentType;
            _shouldCompress = shouldCompress;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = _shouldCompress ? CreateGzipContent(Encoding.UTF8.GetString(_responseContent)) : _responseContent;

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(content),
            };

            if (_contentLength.HasValue)
            {
                response.Content.Headers.ContentLength = _contentLength.Value;
            }

            if (!string.IsNullOrEmpty(_contentType))
            {
                response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(_contentType);
            }

            return await Task.FromResult(response);
        }
    }

    // R-14: Compressed Size Limits
    [Fact]
    public async Task FetchXmltvAsync_CompressedUnder50MB_ReturnsValidContent()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com/guide.xml.gz" };
        const string testContent = "<?xml version=\"1.0\"?><tv><channel id=\"ch1\"><display-name>Test</display-name></channel></tv>";
        var gzipContent = CreateGzipContent(testContent);

        var httpClient = CreateMockHttpClient(gzipContent, gzipContent.Length);
        var fetcher = CreateFetcher(httpClient);

        var result = await fetcher.FetchXmltvAsync(source, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Contains("<tv>", result);
        Assert.Null(source.LastFetchError);
    }

    [Fact]
    public async Task FetchXmltvAsync_CompressedExactly50MB_ReturnsValidContent()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com/guide.xml.gz" };
        const long maxCompressed = 50 * 1024 * 1024;

        const string testContent = "<tv><channel id=\"test\" /></tv>";
        var gzipContent = CreateGzipContent(testContent);

        var httpClient = CreateMockHttpClient(gzipContent, maxCompressed);
        var fetcher = CreateFetcher(httpClient);

        var result = await fetcher.FetchXmltvAsync(source, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Null(source.LastFetchError);
    }

    [Fact]
    public async Task FetchXmltvAsync_CompressedOver50MB_ReturnsNullWithError()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com/guide.xml.gz" };
        const long oversizedBytes = (50 * 1024 * 1024) + 1;

        var gzipContent = CreateGzipContent("<tv />");
        var httpClient = CreateMockHttpClient(gzipContent, oversizedBytes);
        var fetcher = CreateFetcher(httpClient);

        var result = await fetcher.FetchXmltvAsync(source, CancellationToken.None);

        Assert.Null(result);
        Assert.NotNull(source.LastFetchError);
        Assert.Contains("exceeds maximum allowed", source.LastFetchError);
        _loggerMock.Verify(
            x => x.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, t) => v.ToString()!.Contains("exceeds maximum allowed")),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task FetchXmltvAsync_GzipContentTypeWithLengthOver50MB_ReturnsNull()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com/guide.xml.gz" };
        const long oversizedBytes = (50 * 1024 * 1024) + (10 * 1024 * 1024);

        var smallContent = new byte[1024];
        var httpClient = CreateMockHttpClient(smallContent, oversizedBytes, "application/gzip");
        var fetcher = CreateFetcher(httpClient);

        var result = await fetcher.FetchXmltvAsync(source, CancellationToken.None);

        Assert.Null(result);
        Assert.NotNull(source.LastFetchError);
        Assert.Contains("exceeds maximum allowed", source.LastFetchError);
    }

    [Theory]
    [InlineData(60L * 1024 * 1024, true)]
    [InlineData(100L * 1024 * 1024, true)]
    [InlineData((100L * 1024 * 1024) + 1, false)]
    public async Task FetchXmltvAsync_PlainContentLength_UsesPlainLimit(long contentLength, bool succeeds)
    {
        const string xml = "<tv />";
        using var httpClient = CreateMockHttpClient(Encoding.UTF8.GetBytes(xml), contentLength);
        var source = new ExternalXmltvSource { SourceUrl = "http://example.invalid/guide" };

        var result = await CreateFetcher(httpClient).FetchXmltvAsync(source, CancellationToken.None);

        if (succeeds)
        {
            Assert.Equal(xml, result);
            Assert.Null(source.LastFetchError);
        }
        else
        {
            Assert.Null(result);
            Assert.Contains("exceeds maximum allowed", source.LastFetchError);
        }
    }

    // R-15: Decompression Bomb Detection
    [Fact]
    public async Task FetchXmltvAsync_CompressionRatio_UnderLimit_Succeeds()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com/guide.xml.gz" };
        const string testContent = "<?xml version=\"1.0\"?><tv><channel id=\"ch1\"><display-name>Test Channel with enough data to avoid high compression ratios</display-name></channel></tv>";

        var gzipContent = CreateGzipContent(testContent);
        var ratio = (double)testContent.Length / gzipContent.Length;

        Assert.True(ratio < 100.0, "Test setup: compression ratio should be under 100:1");

        var httpClient = CreateMockHttpClient(gzipContent, gzipContent.Length);
        var fetcher = CreateFetcher(httpClient);

        var result = await fetcher.FetchXmltvAsync(source, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Null(source.LastFetchError);
    }

    [Fact]
    public async Task FetchXmltvAsync_CompressionRatio_AtLimit_Succeeds()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com/guide.xml.gz" };
        var payload = CreateDecompressedBombPayload(100 * 1024);
        var gzipContent = CreateGzipContent(Encoding.UTF8.GetString(payload));

        var ratio = (double)payload.Length / gzipContent.Length;
        Assert.True(ratio <= 100.0, $"Test setup: compression ratio should be at or below 100:1, got {ratio:F2}:1");

        var httpClient = CreateMockHttpClient(gzipContent, gzipContent.Length);
        var fetcher = CreateFetcher(httpClient);

        var result = await fetcher.FetchXmltvAsync(source, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Null(source.LastFetchError);
    }

    [Fact]
    public async Task FetchXmltvAsync_NormalCompression_Succeeds()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com/guide.xml.gz" };
        var payload = CreateDecompressedBombPayload(5 * 1024 * 1024);
        var gzipContent = CreateGzipContent(Encoding.UTF8.GetString(payload));

        var httpClient = CreateMockHttpClient(gzipContent, gzipContent.Length);
        var fetcher = CreateFetcher(httpClient);

        var result = await fetcher.FetchXmltvAsync(source, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Null(source.LastFetchError);
    }

    [Fact]
    public async Task FetchXmltvAsync_DecompressedExactly100MB_Succeeds()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com/guide.xml.gz" };
        const long max = 100 * 1024 * 1024;

        var payload = CreateDecompressedBombPayload(max - 1024);
        var gzipContent = CreateGzipContent(Encoding.UTF8.GetString(payload));

        var httpClient = CreateMockHttpClient(gzipContent, gzipContent.Length);
        var fetcher = CreateFetcher(httpClient);

        var result = await fetcher.FetchXmltvAsync(source, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Null(source.LastFetchError);
    }

    // R-16: GZIP Header Validation
    [Fact]
    public async Task FetchXmltvAsync_ValidGzipHeader_MagicBytes_Succeeds()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com/guide.xml.gz" };
        const string testContent = "<?xml version=\"1.0\"?><tv><channel id=\"ch1\"><display-name>Test</display-name></channel></tv>";
        var gzipContent = CreateGzipContent(testContent);

        Assert.True(gzipContent[0] == 0x1f && gzipContent[1] == 0x8b, "Test setup: GZIP magic bytes should be present");

        var httpClient = CreateMockHttpClient(gzipContent, gzipContent.Length);
        var fetcher = CreateFetcher(httpClient);

        var result = await fetcher.FetchXmltvAsync(source, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Null(source.LastFetchError);
    }

    [Fact]
    public async Task FetchXmltvAsync_InvalidGzipHeader_MissingMagicBytes_Throws()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com/guide.xml.gz" };
        var invalidGzip = new byte[] { 0x20, 0x8b, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00 };

        var httpClient = CreateMockHttpClient(invalidGzip, invalidGzip.Length, "application/gzip");
        var fetcher = CreateFetcher(httpClient);

        var result = await fetcher.FetchXmltvAsync(source, CancellationToken.None);

        Assert.Null(result);
        Assert.NotNull(source.LastFetchError);
    }

    [Fact]
    public async Task FetchXmltvAsync_TruncatedGzipHeader_LogsWarning()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com/guide.xml.gz" };
        const string testContent = "<?xml version=\"1.0\"?><tv></tv>";
        var truncatedGzip = CreateGzipContent(testContent, truncate: true, truncateToBytes: 1);

        var httpClient = CreateMockHttpClient(truncatedGzip, truncatedGzip.Length, "application/gzip");
        var fetcher = CreateFetcher(httpClient);

        var result = await fetcher.FetchXmltvAsync(source, CancellationToken.None);

        _loggerMock.Verify(
            x => x.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, t) => v.ToString()!.Contains("Truncated GZIP")),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task FetchXmltvAsync_GzipWithInvalidCompressionMethod_Throws()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com/guide.xml.gz" };

        var invalidGzip = new byte[] { 0x1f, 0x8b, 0x09, 0x00, 0x00, 0x00, 0x00, 0x00, 0x03, 0x00 };

        var httpClient = CreateMockHttpClient(invalidGzip, invalidGzip.Length, "application/gzip");
        var fetcher = CreateFetcher(httpClient);

        var result = await fetcher.FetchXmltvAsync(source, CancellationToken.None);

        Assert.Null(result);
        Assert.NotNull(source.LastFetchError);
    }

    [Fact]
    public async Task FetchXmltvAsync_ValidGzipContent_Decompresses()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com/guide.xml.gz" };
        const string testContent = "<?xml version=\"1.0\"?><tv><channel id=\"ch1\"><display-name>Test</display-name></channel></tv>";

        var gzipContent = CreateGzipContent(testContent);

        var httpClient = CreateMockHttpClient(gzipContent, gzipContent.Length);
        var fetcher = CreateFetcher(httpClient);

        var result = await fetcher.FetchXmltvAsync(source, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Contains(testContent, result);
        Assert.Null(source.LastFetchError);
    }

    [Fact]
    public async Task FetchXmltvAsync_HttpError_ReturnsNullWithError()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com/guide.xml.gz" };
        var mockHandler = new FailingHttpMessageHandler();
        var httpClient = new HttpClient(mockHandler);
        var fetcher = CreateFetcher(httpClient);

        var result = await fetcher.FetchXmltvAsync(source, CancellationToken.None);

        Assert.Null(result);
        Assert.NotNull(source.LastFetchError);
        Assert.Contains("HTTP error", source.LastFetchError);
    }

    [Fact]
    public async Task FetchXmltvAsync_EmptySourceUrl_ReturnsNullWithError()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = string.Empty };
        var fetcher = CreateFetcher();

        var result = await fetcher.FetchXmltvAsync(source, CancellationToken.None);

        Assert.Null(result);
        Assert.NotNull(source.LastFetchError);
        Assert.Contains("URL is empty", source.LastFetchError);
    }

    [Fact]
    public async Task FetchXmltvAsync_CancellationToken_PropagatesCancellation()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com/guide.xml.gz" };
        var mockHandler = new SlowHttpMessageHandler();
        var httpClient = new HttpClient(mockHandler);
        var fetcher = CreateFetcher(httpClient);

        var cts = new CancellationTokenSource();
        cts.CancelAfter(10);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetcher.FetchXmltvAsync(source, cts.Token));

        Assert.Equal(cts.Token, exception.CancellationToken);
        Assert.NotNull(source.LastFetchError);
        Assert.Contains("cancelled", source.LastFetchError, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FetchXmltvAsync_RequestedCancellation_PropagatesWithoutExceptionDetails(bool duringRead)
    {
        const string secretUrl = "https://sensitive-user:sensitive-password@sensitive-host.invalid/sensitive-path?token=sensitive-query";
        using var cts = new CancellationTokenSource();
        using var httpClient = new HttpClient(new DelegateHttpMessageHandler(() =>
        {
            if (duringRead)
            {
                return CreateStreamResponse(
                    new SyntheticStream(10, false, new OperationCanceledException(secretUrl), () => cts.Cancel()),
                    null);
            }

            cts.Cancel();
            throw new OperationCanceledException(secretUrl);
        }));
        var source = new ExternalXmltvSource { SourceUrl = secretUrl };

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateFetcher(httpClient).FetchXmltvAsync(source, cts.Token));

        Assert.Equal(cts.Token, exception.CancellationToken);
        Assert.False(exception.ToString().Contains("sensitive-", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Fetch cancelled", source.LastFetchError);
        foreach (var invocation in _loggerMock.Invocations)
        {
            if (invocation.Method.Name == nameof(ILogger.Log))
            {
                Assert.False(invocation.Arguments[3] is Exception);
                Assert.False(invocation.Arguments[2]?.ToString()?.Contains("sensitive-", StringComparison.OrdinalIgnoreCase) ?? false);
            }
        }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("status")]
    [InlineData("oversized")]
    [InlineData("http")]
    [InlineData("unexpected")]
    [InlineData("cancelled")]
    [InlineData("read")]
    [InlineData("invalid-data")]
    [InlineData("read-cancelled")]
    public async Task FetchXmltvAsync_SecretUrlAndErrors_AreNotLoggedOrPersisted(string scenario)
    {
        const string secretUrl = "https://sensitive-user:sensitive-password@sensitive-host.invalid/sensitive-path?token=sensitive-query";
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = secretUrl };
        using var httpClient = new HttpClient(new DelegateHttpMessageHandler(() => scenario switch
        {
            "success" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<tv />") },
            "status" => new HttpResponseMessage(HttpStatusCode.Forbidden) { ReasonPhrase = secretUrl },
            "oversized" => CreateStreamResponse(new SyntheticStream(2, true), 50L * 1024 * 1024 + 1),
            "http" => throw new HttpRequestException(secretUrl, new IOException(secretUrl)),
            "unexpected" => throw new InvalidOperationException(secretUrl, new Exception(secretUrl)),
            "cancelled" => throw new OperationCanceledException(secretUrl),
            "read" => CreateStreamResponse(new SyntheticStream(10, false, new IOException(secretUrl)), null),
            "invalid-data" => CreateStreamResponse(new SyntheticStream(10, false, new InvalidDataException(secretUrl)), null),
            "read-cancelled" => CreateStreamResponse(new SyntheticStream(10, false, new OperationCanceledException(secretUrl)), null),
            _ => throw new InvalidOperationException(),
        }));
        var fetcher = CreateFetcher(httpClient);

        var result = await fetcher.FetchXmltvAsync(source, CancellationToken.None);

        if (scenario == "success")
        {
            Assert.Equal("<tv />", result);
            Assert.True(source.LastFetchError?.Length == null);
        }
        else
        {
            Assert.Null(result);
            Assert.NotNull(source.LastFetchError);
            Assert.True(source.LastFetchUtc == default);
            Assert.True(scenario != "status" || source.LastFetchError == "HTTP 403");
            Assert.True(scenario != "cancelled" || source.LastFetchError == "Fetch timed out or was cancelled by HTTP client");
            Assert.True(scenario != "read" || source.LastFetchError == "Error reading XMLTV content");
            Assert.True(scenario != "invalid-data" || source.LastFetchError == "Invalid compressed XMLTV content");
            Assert.True(scenario != "read-cancelled" || source.LastFetchError == "Fetch timed out or was cancelled by HTTP client");
        }

        Assert.False(source.LastFetchError?.Contains("sensitive-", StringComparison.OrdinalIgnoreCase) ?? false);
        Assert.NotEmpty(_loggerMock.Invocations);
        foreach (var invocation in _loggerMock.Invocations)
        {
            if (invocation.Method.Name != nameof(ILogger.Log))
            {
                continue;
            }

            Assert.False(invocation.Arguments[3] is Exception);
            Assert.False(invocation.Arguments[2]?.ToString()?.Contains("sensitive-", StringComparison.OrdinalIgnoreCase) ?? false);
            if (invocation.Arguments[2] is IEnumerable<KeyValuePair<string, object?>> fields)
            {
                foreach (var field in fields)
                {
                    Assert.False(field.Value?.ToString()?.Contains("sensitive-", StringComparison.OrdinalIgnoreCase) ?? false);
                }
            }
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task FetchXmltvAsync_UntrustedLength_StopsReadingAtContentLimit(bool gzip, bool falseLength)
    {
        long limit = (gzip ? 50L : 100L) * 1024 * 1024;
        using var stream = new SyntheticStream(limit + 200000, gzip);
        using var httpClient = new HttpClient(new DelegateHttpMessageHandler(() => CreateStreamResponse(stream, falseLength ? 1 : null)));
        var source = new ExternalXmltvSource { SourceUrl = "http://example.invalid/guide" };

        var result = await CreateFetcher(httpClient).FetchXmltvAsync(source, CancellationToken.None);

        Assert.Null(result);
        Assert.Equal("XMLTV content exceeds size or compression limits", source.LastFetchError);
        Assert.InRange(stream.BytesRead, limit + 1, limit + 81920);
        Assert.True(source.LastFetchUtc == default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FetchXmltvAsync_CompressionRatio_UsesActualBytes(bool falseLength)
    {
        var gzip = CreateGzipContent(new string('x', 200000));
        using var httpClient = new HttpClient(new DelegateHttpMessageHandler(() =>
            CreateStreamResponse(new NonSeekableStream(gzip), falseLength ? 10 * 1024 * 1024 : null)));
        var source = new ExternalXmltvSource { SourceUrl = "http://example.invalid/guide" };

        var result = await CreateFetcher(httpClient).FetchXmltvAsync(source, CancellationToken.None);

        Assert.Null(result);
        Assert.Equal("XMLTV content exceeds size or compression limits", source.LastFetchError);
        Assert.True(source.LastFetchUtc == default);
    }

    [Fact]
    public async Task FetchXmltvAsync_FragmentedGzipHeader_Decompresses()
    {
        const string xml = "<tv><channel id=\"test\" /></tv>";
        var bytes = CreateGzipContent(xml);
        using var stream = new FragmentedStream(bytes);
        using var httpClient = new HttpClient(new DelegateHttpMessageHandler(() => CreateStreamResponse(stream, null)));
        var source = new ExternalXmltvSource { SourceUrl = "http://example.invalid/guide" };

        var result = await CreateFetcher(httpClient).FetchXmltvAsync(source, CancellationToken.None);

        Assert.Equal(xml, result);
        Assert.Null(source.LastFetchError);
    }

    [Fact]
    public async Task FetchXmltvToStreamAsync_LargePlainXmlUsesBoundedStreaming()
    {
        const long payloadBytes = 101L * 1024 * 1024;
        using var responseStream = new LargeXmlStream(payloadBytes);
        using var httpClient = new HttpClient(new DelegateHttpMessageHandler(
            () => CreateStreamResponse(responseStream, responseStream.Length)));
        var source = new ExternalXmltvSource { SourceUrl = "http://example.invalid/large.xml" };
        var destination = new CountingWriteStream();

        var fetched = await CreateFetcher(httpClient).FetchXmltvToStreamAsync(
            source,
            destination,
            CancellationToken.None);

        Assert.True(fetched);
        Assert.Equal(responseStream.Length, destination.BytesWritten);
        Assert.Null(source.LastFetchError);

        using var parseStream = new LargeXmlStream(payloadBytes);
        var parsedChannels = new ExternalXmltvParser(NullLogger<ExternalXmltvParser>.Instance)
            .ParseXmltvChannels(parseStream, source, CancellationToken.None);
        Assert.Equal("large", Assert.Single(parsedChannels).ChannelId);
        Assert.Null(source.LastParseError);
    }

    [Fact]
    public async Task FetchXmltvToStreamAsync_GzipContentStreamsDecompressedXml()
    {
        const string xml = "<tv><channel id=\"compressed\"><display-name>Compressed</display-name></channel></tv>";
        using var responseStream = new NonSeekableStream(CreateGzipContent(xml));
        using var httpClient = new HttpClient(new DelegateHttpMessageHandler(
            () => CreateStreamResponse(responseStream, null)));
        var source = new ExternalXmltvSource { SourceUrl = "http://example.invalid/guide.xml.gz" };
        using var destination = new MemoryStream();

        var fetched = await CreateFetcher(httpClient).FetchXmltvToStreamAsync(
            source,
            destination,
            CancellationToken.None);

        Assert.True(fetched);
        Assert.Equal(xml, Encoding.UTF8.GetString(destination.ToArray()));
        Assert.Null(source.LastFetchError);
    }

    [Theory]
    [InlineData("empty", false)]
    [InlineData("one-byte", false)]
    [InlineData("plain", false)]
    [InlineData("gzip", false)]
    [InlineData("empty", true)]
    [InlineData("one-byte", true)]
    [InlineData("plain", true)]
    [InlineData("gzip", true)]
    public async Task Fetch_StalledBodyTimesOutWithoutExposingUrl(string body, bool legacy)
    {
        const string secretUrl = "https://sensitive-user:sensitive-password@example.invalid/guide?token=sensitive-token";
        byte[] prefix = body switch
        {
            "empty" => [],
            "one-byte" => [(byte)'<'],
            "plain" => Encoding.UTF8.GetBytes("<tv><channel id=\"partial\">"),
            "gzip" => CreateGzipContent("<tv><channel id=\"partial\"><display-name>Channel</display-name></channel></tv>")[..20],
            _ => throw new InvalidOperationException(),
        };
        using var timeout = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        using var stream = new StallingReadStream(prefix);
        using var httpClient = new HttpClient(new DelegateHttpMessageHandler(() => CreateStreamResponse(stream, null)));
        var fetcher = new ExternalXmltvFetcher(_loggerMock.Object, httpClient, () => timeout);
        var previousFetch = DateTime.UtcNow.AddDays(-1);
        var source = new ExternalXmltvSource { SourceUrl = secretUrl, LastFetchUtc = previousFetch };
        using var destination = new MemoryStream();

        try
        {
            Task<bool> fetch = legacy
                ? FetchLegacyAsync(fetcher, source, caller.Token)
                : fetcher.FetchXmltvToStreamAsync(source, destination, caller.Token);
            await stream.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            timeout.Cancel();

            Assert.False(await fetch.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Contains("timed out", source.LastFetchError, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("sensitive-", source.LastFetchError, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(previousFetch, source.LastFetchUtc);
            Assert.True(stream.Disposed);
            foreach (var invocation in _loggerMock.Invocations)
            {
                if (invocation.Method.Name == nameof(ILogger.Log))
                {
                    Assert.False(invocation.Arguments[3] is Exception);
                    Assert.DoesNotContain("sensitive-", invocation.Arguments[2]?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        finally
        {
            caller.Cancel();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fetch_StalledBodyPreservesCallerCancellation(bool legacy)
    {
        using var timeout = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        using var stream = new StallingReadStream(Encoding.UTF8.GetBytes("<tv>"));
        using var httpClient = new HttpClient(new DelegateHttpMessageHandler(() => CreateStreamResponse(stream, null)));
        var fetcher = new ExternalXmltvFetcher(_loggerMock.Object, httpClient, () => timeout);
        var source = new ExternalXmltvSource { SourceUrl = "https://example.invalid/guide" };
        using var destination = new MemoryStream();
        try
        {
            Task<bool> fetch = legacy
                ? FetchLegacyAsync(fetcher, source, caller.Token)
                : fetcher.FetchXmltvToStreamAsync(source, destination, caller.Token);
            await stream.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            caller.Cancel();
            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => await fetch.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(caller.Token, exception.CancellationToken);
            Assert.Equal("Fetch cancelled", source.LastFetchError);
            Assert.False(timeout.IsCancellationRequested);
            Assert.True(stream.Disposed);
        }
        finally
        {
            caller.Cancel();
        }
    }

    [Fact]
    public async Task FetchXmltvToStreamAsync_StalledRequestTimesOut()
    {
        using var timeout = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        var handler = new BlockingRequestHandler();
        using var httpClient = new HttpClient(handler);
        var fetcher = new ExternalXmltvFetcher(_loggerMock.Object, httpClient, () => timeout);
        var source = new ExternalXmltvSource { SourceUrl = "https://example.invalid/guide" };
        using var destination = new MemoryStream();
        try
        {
            var fetch = fetcher.FetchXmltvToStreamAsync(source, destination, caller.Token);
            await handler.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            timeout.Cancel();
            Assert.False(await fetch.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal("Fetch timed out", source.LastFetchError);
        }
        finally
        {
            caller.Cancel();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FetchXmltvToStreamAsync_StalledStagingWriteOrFlushTimesOut(bool flush)
    {
        using var timeout = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        using var httpClient = CreateMockHttpClient(Encoding.UTF8.GetBytes("<tv />"));
        var fetcher = new ExternalXmltvFetcher(_loggerMock.Object, httpClient, () => timeout);
        var source = new ExternalXmltvSource { SourceUrl = "https://example.invalid/guide" };
        using var destination = new StallingWriteStream(flush);
        try
        {
            var fetch = fetcher.FetchXmltvToStreamAsync(source, destination, caller.Token);
            await destination.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            timeout.Cancel();
            Assert.False(await fetch.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal("Fetch timed out", source.LastFetchError);
            Assert.Equal(default, source.LastFetchUtc);
        }
        finally
        {
            caller.Cancel();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FetchXmltvToStreamAsync_SizeLimitStillApplies(bool gzip)
    {
        using var stream = new SyntheticStream(2, gzip);
        long length = gzip ? (50L * 1024 * 1024) + 1 : ExternalXmltvFetcher.MaxStreamingXmltvBytes + 1;
        using var httpClient = new HttpClient(new DelegateHttpMessageHandler(() => CreateStreamResponse(stream, length)));
        using var destination = new MemoryStream();
        var source = new ExternalXmltvSource { SourceUrl = "https://example.invalid/guide" };

        Assert.False(await CreateFetcher(httpClient).FetchXmltvToStreamAsync(source, destination, CancellationToken.None));
        Assert.Contains("exceeds maximum allowed", source.LastFetchError);
    }

    [Fact]
    public async Task FetchXmltvToStreamAsync_DeadlineCoversRedirectsAndFinalBody()
    {
        using var timeout = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        using var stalled = new StallingReadStream([(byte)'<']);
        var terminal = new RedirectChainHandler(stalled);
        using var httpClient = new HttpClient(new RedirectingHandler(terminal));
        var fetcher = new ExternalXmltvFetcher(
            _loggerMock.Object,
            httpClient,
            () => timeout);
        var source = new ExternalXmltvSource { SourceUrl = "https://example.invalid/start" };
        using var destination = new MemoryStream();
        try
        {
            var fetch = fetcher.FetchXmltvToStreamAsync(source, destination, caller.Token);
            await stalled.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            timeout.Cancel();
            Assert.False(await fetch.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(3, terminal.Requests);
            Assert.Equal("Fetch timed out", source.LastFetchError);
        }
        finally
        {
            caller.Cancel();
        }
    }

    [Fact]
    public async Task TimedOutRefreshKeepsLastGoodCacheAndReleasesStagingForRetry()
    {
        const string original = "<tv><channel id=\"first\"><display-name>First</display-name></channel></tv>";
        const string replacement = "<tv><channel id=\"second\"><display-name>Second</display-name></channel></tv>";
        var cacheRoot = Path.Combine(Path.GetTempPath(), "external-xmltv-timeout-" + Guid.NewGuid().ToString("N"));
        using var timeout = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        using var stalled = new StallingReadStream(Encoding.UTF8.GetBytes("<tv><channel id=\"partial\">"));
        int requests = 0;
        using var httpClient = new HttpClient(new DelegateHttpMessageHandler(() => ++requests switch
        {
            1 => CreateStreamResponse(new MemoryStream(Encoding.UTF8.GetBytes(original)), null),
            2 => CreateStreamResponse(stalled, null),
            3 => CreateStreamResponse(new MemoryStream(Encoding.UTF8.GetBytes(replacement)), null),
            _ => throw new InvalidOperationException(),
        }));
        int fetches = 0;
        var fetcher = new ExternalXmltvFetcher(_loggerMock.Object, httpClient, () => ++fetches == 2 ? timeout : new CancellationTokenSource());
        using var store = new ExternalXmltvCacheStore(cacheRoot, NullLogger<ExternalXmltvCacheStore>.Instance);
        using var aggregator = new ExternalXmltvAggregator(
            fetcher,
            new ExternalXmltvParser(NullLogger<ExternalXmltvParser>.Instance),
            store,
            NullLogger<ExternalXmltvAggregator>.Instance);
        var mapping = new ExternalChannelMapping { ExternalChannelId = "first", ProviderId = "provider", StreamId = 42, IsManual = true };
        var source = new ExternalXmltvSource
        {
            SourceId = "source",
            SourceUrl = "https://example.invalid/guide",
            RefreshIntervalHours = 1,
            EnableAutoMatch = false,
            ChannelMappings = [mapping],
        };
        try
        {
            var first = await aggregator.ProcessExternalSourcesAsync([source], [], [], caller.Token);
            var cachedPath = Assert.Single(first).CacheEntry.Path;
            var previousFetch = source.LastFetchUtc;
            File.SetLastWriteTimeUtc(cachedPath, DateTime.UtcNow.AddHours(-2));

            var refresh = aggregator.ProcessExternalSourcesAsync([source], [], [], caller.Token);
            await stalled.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            timeout.Cancel();
            var fallback = await refresh.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(cachedPath, Assert.Single(fallback).CacheEntry.Path);
            Assert.Equal(original, await File.ReadAllTextAsync(cachedPath));
            Assert.Equal(previousFetch, source.LastFetchUtc);
            Assert.Equal("Fetch timed out", source.LastFetchError);
            Assert.Same(mapping, Assert.Single(source.ChannelMappings));
            Assert.Equal("provider", mapping.ProviderId);
            Assert.Equal(42, mapping.StreamId);
            Assert.Empty(Directory.GetFiles(cacheRoot, ".stage-*.tmp"));
            Assert.Empty(Directory.GetFiles(cacheRoot, ".stage-*.lock"));
            Assert.True(stalled.Disposed);

            var retry = await aggregator.ProcessExternalSourcesAsync([source], [], [], caller.Token);
            Assert.Equal(replacement, await File.ReadAllTextAsync(Assert.Single(retry).CacheEntry.Path));
            Assert.Null(source.LastFetchError);
            Assert.Equal(3, requests);
        }
        finally
        {
            caller.Cancel();
            aggregator.Dispose();
            store.Dispose();
            if (Directory.Exists(cacheRoot))
            {
                Directory.Delete(cacheRoot, recursive: true);
            }
        }
    }

    private static async Task<bool> FetchLegacyAsync(ExternalXmltvFetcher fetcher, ExternalXmltvSource source, CancellationToken cancellationToken)
        => await fetcher.FetchXmltvAsync(source, cancellationToken) != null;

    private static HttpResponseMessage CreateStreamResponse(Stream stream, long? contentLength)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentLength = contentLength;
        return response;
    }

    private sealed class DelegateHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpResponseMessage> _response;

        public DelegateHttpMessageHandler(Func<HttpResponseMessage> response) => _response = response;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_response());
    }

    private sealed class RedirectingHandler : DelegatingHandler
    {
        public RedirectingHandler(HttpMessageHandler innerHandler)
            : base(innerHandler)
        {
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (response.StatusCode != HttpStatusCode.Redirect)
            {
                return response;
            }

            var location = response.Headers.Location!;
            response.Dispose();
            using var next = new HttpRequestMessage(HttpMethod.Get, location);
            return await SendAsync(next, cancellationToken);
        }
    }

    private sealed class BlockingRequestHandler : HttpMessageHandler
    {
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Blocked.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class RedirectChainHandler : HttpMessageHandler
    {
        private readonly Stream _body;

        public RedirectChainHandler(Stream body) => _body = body;

        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests++;
            if (Requests == 3)
            {
                return Task.FromResult(CreateStreamResponse(_body, null));
            }

            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://example.invalid/redirect-" + Requests);
            return Task.FromResult(response);
        }
    }

    private sealed class StallingReadStream : Stream
    {
        private readonly byte[] _prefix;
        private int _position;

        public StallingReadStream(byte[] prefix) => _prefix = prefix;

        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Disposed { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < _prefix.Length)
            {
                int count = Math.Min(buffer.Length, _prefix.Length - _position);
                _prefix.AsMemory(_position, count).CopyTo(buffer);
                _position += count;
                return count;
            }

            Blocked.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class StallingWriteStream : MemoryStream
    {
        private readonly bool _stallOnFlush;

        public StallingWriteStream(bool stallOnFlush) => _stallOnFlush = stallOnFlush;

        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => _stallOnFlush ? base.WriteAsync(buffer, cancellationToken) : new ValueTask(StallAsync(cancellationToken));

        public override Task FlushAsync(CancellationToken cancellationToken)
            => _stallOnFlush ? StallAsync(cancellationToken) : base.FlushAsync(cancellationToken);

        private async Task StallAsync(CancellationToken cancellationToken)
        {
            Blocked.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class SyntheticStream : Stream
    {
        private readonly long _length;
        private readonly bool _gzip;
        private readonly Exception? _readException;
        private readonly Action? _beforeException;

        public SyntheticStream(long length, bool gzip, Exception? readException = null, Action? beforeException = null)
        {
            _length = length;
            _gzip = gzip;
            _readException = readException;
            _beforeException = beforeException;
        }

        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (BytesRead > 0 && _readException != null)
            {
                _beforeException?.Invoke();
                throw _readException;
            }

            int count = (int)Math.Min(buffer.Length, _length - BytesRead);
            buffer.Span[..count].Clear();
            if (_gzip && BytesRead == 0 && count >= 2)
            {
                buffer.Span[0] = 0x1f;
                buffer.Span[1] = 0x8b;
            }

            BytesRead += count;
            return ValueTask.FromResult(count);
        }
    }

    private sealed class FragmentedStream : MemoryStream
    {
        public FragmentedStream(byte[] content)
            : base(content)
        {
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(buffer.Length, 1)], cancellationToken);
    }

    private sealed class NonSeekableStream : MemoryStream
    {
        public NonSeekableStream(byte[] content)
            : base(content)
        {
        }

        public override bool CanSeek => false;
    }

    private sealed class LargeXmlStream : Stream
    {
        private readonly byte[] _prefix = Encoding.UTF8.GetBytes(
            "<tv><channel id=\"large\"><display-name>Large</display-name></channel>");
        private readonly byte[] _suffix = Encoding.UTF8.GetBytes("</tv>");
        private readonly long _length;
        private long _position;

        public LargeXmlStream(long length)
        {
            _length = Math.Max(length, _prefix.Length + _suffix.Length);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => ReadCore(buffer.AsSpan(offset, count));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadCore(buffer.Span));
        }

        private int ReadCore(Span<byte> destination)
        {
            int count = (int)Math.Min(destination.Length, _length - _position);
            int written = 0;
            while (written < count)
            {
                if (_position < _prefix.Length)
                {
                    int prefixCount = (int)Math.Min(count - written, _prefix.Length - _position);
                    _prefix.AsSpan((int)_position, prefixCount).CopyTo(destination[written..]);
                    _position += prefixCount;
                    written += prefixCount;
                }
                else if (_position < _length - _suffix.Length)
                {
                    int paddingCount = (int)Math.Min(count - written, _length - _suffix.Length - _position);
                    destination.Slice(written, paddingCount).Fill((byte)' ');
                    _position += paddingCount;
                    written += paddingCount;
                }
                else
                {
                    int suffixOffset = (int)(_position - (_length - _suffix.Length));
                    int suffixCount = Math.Min(count - written, _suffix.Length - suffixOffset);
                    _suffix.AsSpan(suffixOffset, suffixCount).CopyTo(destination[written..]);
                    _position += suffixCount;
                    written += suffixCount;
                }
            }

            return count;
        }
    }

    private sealed class CountingWriteStream : Stream
    {
        public long BytesWritten { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush()
        {
        }

        public override void Write(byte[] buffer, int offset, int count) => BytesWritten += count;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BytesWritten += buffer.Length;
            return ValueTask.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private class FailingHttpMessageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            throw new HttpRequestException("Connection failed");
        }
    }

    private class SlowHttpMessageHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(5000, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
