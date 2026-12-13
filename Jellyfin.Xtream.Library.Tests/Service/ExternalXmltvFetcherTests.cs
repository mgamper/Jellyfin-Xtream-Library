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

        var testContent = new string('x', (int)(maxCompressed - 1000));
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

        var gzipContent = new byte[oversizedBytes];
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
                It.Is<It.IsAnyType>((v, t) => v.ToString()!.Contains("exceeds max compressed size")),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task FetchXmltvAsync_ContentLengthHeaderOver50MB_ReturnsNullWithoutFetch()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com/guide.xml.gz" };
        const long oversizedBytes = (50 * 1024 * 1024) + (10 * 1024 * 1024);

        var smallContent = new byte[1024];
        var httpClient = CreateMockHttpClient(smallContent, oversizedBytes);
        var fetcher = CreateFetcher(httpClient);

        var result = await fetcher.FetchXmltvAsync(source, CancellationToken.None);

        Assert.Null(result);
        Assert.NotNull(source.LastFetchError);
        Assert.Contains("exceeds maximum allowed", source.LastFetchError);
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
    public async Task FetchXmltvAsync_CancellationToken_ReturnsCancelledError()
    {
        var source = new ExternalXmltvSource { SourceId = "test", SourceUrl = "http://test.com/guide.xml.gz" };
        var mockHandler = new SlowHttpMessageHandler();
        var httpClient = new HttpClient(mockHandler);
        var fetcher = CreateFetcher(httpClient);

        var cts = new CancellationTokenSource();
        cts.CancelAfter(10);

        var result = await fetcher.FetchXmltvAsync(source, cts.Token);

        Assert.Null(result);
        Assert.NotNull(source.LastFetchError);
        Assert.Contains("cancelled", source.LastFetchError, StringComparison.OrdinalIgnoreCase);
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
