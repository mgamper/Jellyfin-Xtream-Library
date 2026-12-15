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
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Service for fetching and caching external XMLTV EPG sources.
/// Handles gzip detection and decompression transparently.
/// </summary>
public class ExternalXmltvFetcher
{
    /// <summary>
    /// Maximum allowed size of compressed XMLTV content (50 MB).
    /// </summary>
    private const long MaxCompressedXmltvBytes = 50 * 1024 * 1024;

    /// <summary>
    /// Maximum allowed size of decompressed XMLTV content for the legacy string API (100 MB).
    /// </summary>
    private const long MaxDecompressedXmltvBytes = 100 * 1024 * 1024;

    /// <summary>
    /// Maximum allowed size of decompressed XMLTV content for the streaming API.
    /// </summary>
    public const long MaxStreamingXmltvBytes = 256L * 1024 * 1024;

    /// <summary>
    /// Maximum allowed compression ratio (100:1) to detect decompression bombs.
    /// </summary>
    private const double MaxCompressionRatio = 100.0;

    private static readonly TimeSpan FetchTimeout = TimeSpan.FromMinutes(10);

    private readonly HttpClient _httpClient;
    private readonly ILogger<ExternalXmltvFetcher> _logger;
    private readonly Func<CancellationTokenSource> _createTimeoutSource;

    /// <summary>
    /// Initializes a new instance of the <see cref="ExternalXmltvFetcher"/> class.
    /// </summary>
    /// <param name="logger">The logger instance.</param>
    /// <param name="httpClient">The HTTP client. If null, a default instance is created.</param>
    public ExternalXmltvFetcher(ILogger<ExternalXmltvFetcher> logger, HttpClient? httpClient = null)
        : this(logger, httpClient, static () => new CancellationTokenSource(FetchTimeout))
    {
    }

    internal ExternalXmltvFetcher(
        ILogger<ExternalXmltvFetcher> logger,
        HttpClient? httpClient,
        Func<CancellationTokenSource> createTimeoutSource)
    {
        _logger = logger;
        _httpClient = httpClient ?? new HttpClient();
        _createTimeoutSource = createTimeoutSource;
        if (_httpClient.Timeout > FetchTimeout)
        {
            _httpClient.Timeout = FetchTimeout;
        }
    }

    /// <summary>
    /// Fetches, bounds, and decompresses XMLTV directly into a caller-owned staging stream.
    /// </summary>
    /// <param name="source">The configured source.</param>
    /// <param name="destination">The stream receiving decompressed UTF-8 XML bytes.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when the entire response was transferred successfully.</returns>
    public async Task<bool> FetchXmltvToStreamAsync(
        ExternalXmltvSource source,
        Stream destination,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite)
        {
            throw new ArgumentException("The XMLTV destination stream must be writable.", nameof(destination));
        }

        using var timeoutSource = _createTimeoutSource();
        using var fetchCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        var fetchToken = fetchCancellation.Token;
        try
        {
            fetchToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(source.SourceUrl))
            {
                source.LastFetchError = "Source URL is empty";
                return false;
            }

            using var response = await _httpClient.GetAsync(
                source.SourceUrl,
                HttpCompletionOption.ResponseHeadersRead,
                fetchToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                source.LastFetchError = $"HTTP {(int)response.StatusCode}";
                _logger.LogWarning("Failed to fetch XMLTV source: HTTP {StatusCode}", (int)response.StatusCode);
                return false;
            }

            var responseStream = await response.Content.ReadAsStreamAsync(fetchToken).ConfigureAwait(false);
            await using var responseStreamLifetime = responseStream.ConfigureAwait(false);
            var prefix = new byte[2];
            int prefixLength = 0;
            while (prefixLength < prefix.Length)
            {
                int read = await responseStream.ReadAsync(
                    prefix.AsMemory(prefixLength, prefix.Length - prefixLength),
                    fetchToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                prefixLength += read;
            }

            bool isGzip = prefixLength == 2 && prefix[0] == 0x1f && prefix[1] == 0x8b;
            var contentType = response.Content.Headers.ContentType?.MediaType;
            if (!isGzip && !string.IsNullOrEmpty(contentType) && contentType.Contains("gzip", StringComparison.OrdinalIgnoreCase))
            {
                isGzip = true;
            }

            long compressedLimit = isGzip ? MaxCompressedXmltvBytes : MaxStreamingXmltvBytes;
            long? contentLength = response.Content.Headers.ContentLength;
            if (contentLength is long advertisedLength && advertisedLength > compressedLimit)
            {
                source.LastFetchError = $"Content size exceeds maximum allowed {compressedLimit} bytes";
                _logger.LogWarning("XMLTV source exceeds the configured transfer size limit");
                return false;
            }

            var prefixedStream = new PrefixReadStream(prefix, prefixLength, responseStream, leaveOpen: true);
            await using var prefixedStreamLifetime = prefixedStream.ConfigureAwait(false);
            var boundedInput = new BoundedReadStream(prefixedStream, compressedLimit, leaveOpen: true);
            await using var boundedInputLifetime = boundedInput.ConfigureAwait(false);
            long decompressedBytes;

            if (isGzip)
            {
                using var gzipStream = new GZipStream(boundedInput, CompressionMode.Decompress, leaveOpen: true);
                decompressedBytes = await CopyDecompressedAsync(
                    gzipStream,
                    destination,
                    boundedInput,
                    fetchToken).ConfigureAwait(false);
            }
            else
            {
                decompressedBytes = await CopyDecompressedAsync(
                    boundedInput,
                    destination,
                    boundedInput,
                    fetchToken).ConfigureAwait(false);
            }

            if (isGzip
                && boundedInput.BytesRead > 0
                && (double)decompressedBytes / boundedInput.BytesRead > MaxCompressionRatio)
            {
                source.LastFetchError = "XMLTV compression ratio exceeds the configured limit";
                _logger.LogWarning("XMLTV content exceeds the configured compression ratio limit");
                return false;
            }

            if (decompressedBytes == 0)
            {
                source.LastFetchError = "XMLTV response is empty";
                return false;
            }

            await destination.FlushAsync(fetchToken).ConfigureAwait(false);
            fetchToken.ThrowIfCancellationRequested();
            source.LastFetchUtc = DateTime.UtcNow;
            source.LastFetchError = null;
            _logger.LogInformation("Fetched external XMLTV source ({CompressedBytes} bytes transferred, {DecompressedBytes} bytes)", boundedInput.BytesRead, decompressedBytes);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            source.LastFetchError = "Fetch cancelled";
            throw new OperationCanceledException(cancellationToken);
        }
        catch (InvalidDataException)
        {
            source.LastFetchError = "Invalid or oversized compressed XMLTV content";
            _logger.LogWarning("Invalid or oversized compressed XMLTV content");
            return false;
        }
        catch (IOException)
        {
            source.LastFetchError = "Error reading XMLTV content";
            _logger.LogWarning("Error reading XMLTV content");
            return false;
        }
        catch (HttpRequestException)
        {
            source.LastFetchError = "HTTP error fetching XMLTV source";
            _logger.LogWarning("HTTP error fetching XMLTV source");
            return false;
        }
        catch (OperationCanceledException)
        {
            source.LastFetchError = "Fetch timed out";
            _logger.LogWarning("XMLTV source fetch timed out");
            return false;
        }
        catch (Exception)
        {
            source.LastFetchError = "Unexpected error fetching XMLTV source";
            _logger.LogError("Unexpected error fetching XMLTV source");
            return false;
        }
    }

    private static async Task<long> CopyDecompressedAsync(
        Stream source,
        Stream destination,
        BoundedReadStream boundedInput,
        CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (read > MaxStreamingXmltvBytes - total)
            {
                throw new InvalidDataException("Decompressed XMLTV content exceeds the configured limit.");
            }

            total += read;
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);

            if (boundedInput.BytesRead > 0
                && total > MaxStreamingXmltvBytes)
            {
                throw new InvalidDataException("Decompressed XMLTV content exceeds the configured limit.");
            }
        }

        return total;
    }

    /// <summary>
    /// Fetches an external XMLTV source and returns the decompressed XML content as a string.
    /// Transparently detects and decompresses gzip-compressed responses.
    /// </summary>
    /// <param name="source">The external XMLTV source configuration.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The decompressed XML content, or null if fetch fails.</returns>
    /// <exception cref="OperationCanceledException">The caller requests cancellation.</exception>
    public async Task<string?> FetchXmltvAsync(ExternalXmltvSource source, CancellationToken cancellationToken)
    {
        using var timeoutSource = _createTimeoutSource();
        using var fetchCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        var fetchToken = fetchCancellation.Token;
        try
        {
            fetchToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(source.SourceUrl))
            {
                source.LastFetchError = "Source URL is empty";
                return null;
            }

            _logger.LogInformation("Fetching external XMLTV source");

            using var response = await _httpClient.GetAsync(source.SourceUrl, HttpCompletionOption.ResponseHeadersRead, fetchToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                source.LastFetchError = $"HTTP {(int)response.StatusCode}";
                _logger.LogWarning("Failed to fetch XMLTV source: HTTP {StatusCode}", (int)response.StatusCode);
                return null;
            }

            using var contentStream = await response.Content.ReadAsStreamAsync(fetchToken).ConfigureAwait(false);
            var (xml, error) = await DecompressIfNeededAsync(
                contentStream,
                response.Content.Headers.ContentType?.MediaType,
                response.Content.Headers.ContentLength,
                fetchToken).ConfigureAwait(false);
            fetchToken.ThrowIfCancellationRequested();
            if (xml == null)
            {
                source.LastFetchError = error;
                _logger.LogWarning("XMLTV source fetch failed: {Error}", error);
                return null;
            }

            source.LastFetchUtc = DateTime.UtcNow;
            source.LastFetchError = null;
            _logger.LogInformation("Successfully fetched external XMLTV source ({BytesLength} bytes decompressed)", xml.Length);

            return xml;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            source.LastFetchError = "Fetch cancelled";
            _logger.LogWarning("Fetch cancelled for XMLTV source");
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            source.LastFetchError = "Fetch timed out or was cancelled by HTTP client";
            _logger.LogWarning("XMLTV source fetch timed out or was cancelled by HTTP client");
            return null;
        }
        catch (HttpRequestException)
        {
            source.LastFetchError = "HTTP error fetching XMLTV source";
            _logger.LogWarning("HTTP error fetching XMLTV source");
            return null;
        }
        catch (InvalidDataException)
        {
            source.LastFetchError = "Invalid compressed XMLTV content";
            _logger.LogWarning("Invalid compressed XMLTV content");
            return null;
        }
        catch (IOException)
        {
            source.LastFetchError = "Error reading XMLTV content";
            _logger.LogWarning("Error reading XMLTV content");
            return null;
        }
        catch (Exception)
        {
            source.LastFetchError = "Unexpected error fetching XMLTV source";
            _logger.LogError("Unexpected error fetching XMLTV source");
            return null;
        }
    }

    /// <summary>
    /// Determines if content is gzip-compressed by checking magic bytes and/or Content-Type.
    /// Decompresses gzip or returns uncompressed content as UTF-8 string.
    /// Enforces size limits and detects decompression bombs.
    /// </summary>
    /// <param name="stream">The input stream (may be gzip-compressed).</param>
    /// <param name="contentType">The Content-Type header value, if available (e.g., "application/gzip").</param>
    /// <param name="contentLength">The advertised content length, if available.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The content as a UTF-8 string, or a safe error describing a content limit failure.</returns>
    private async Task<(string? Content, string? Error)> DecompressIfNeededAsync(
        Stream stream,
        string? contentType,
        long? contentLength,
        CancellationToken cancellationToken)
    {
        const int gzipHeaderSize = 2;
        const byte gzipByte1 = 0x1f;
        const byte gzipByte2 = 0x8b;

        var buffer = new byte[gzipHeaderSize];
        int bytesRead = 0;
        while (bytesRead < gzipHeaderSize)
        {
            int count = await stream.ReadAsync(new Memory<byte>(buffer, bytesRead, gzipHeaderSize - bytesRead), cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                break;
            }

            bytesRead += count;
        }

        // Validate GZIP header if present
        bool isGzip = bytesRead == gzipHeaderSize && buffer[0] == gzipByte1 && buffer[1] == gzipByte2;

        if (!isGzip && bytesRead > 0 && bytesRead < gzipHeaderSize && !string.IsNullOrEmpty(contentType) && contentType.Contains("gzip", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Truncated GZIP header detected: only {BytesRead} bytes read instead of {HeaderSize}", bytesRead, gzipHeaderSize);
        }

        if (!isGzip && !string.IsNullOrEmpty(contentType) && contentType.Contains("gzip", StringComparison.OrdinalIgnoreCase))
        {
            isGzip = true;
        }

        long inputLimit = isGzip ? MaxCompressedXmltvBytes : MaxDecompressedXmltvBytes;
        if (contentLength is long length && length > inputLimit)
        {
            return (null, $"Content size {length} exceeds maximum allowed {inputLimit} bytes");
        }

        using var memoryStream = new MemoryStream();

        if (isGzip)
        {
            await memoryStream.WriteAsync(new ReadOnlyMemory<byte>(buffer, 0, bytesRead), cancellationToken).ConfigureAwait(false);
            if (!await CopyBoundedAsync(stream, memoryStream, MaxCompressedXmltvBytes, cancellationToken).ConfigureAwait(false))
            {
                return (null, "XMLTV content exceeds size or compression limits");
            }

            memoryStream.Seek(0, SeekOrigin.Begin);

            long actualCompressedSize = memoryStream.Length;
            using var gzipStream = new GZipStream(memoryStream, CompressionMode.Decompress);
            using var decompressedStream = new MemoryStream();

            long decompressedBytes = 0;
            byte[] copyBuffer = new byte[81920];
            int bytesToRead;
            while ((bytesToRead = await gzipStream.ReadAsync(copyBuffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                decompressedBytes += bytesToRead;

                if (decompressedBytes > MaxDecompressedXmltvBytes
                    || (actualCompressedSize > 0 && (double)decompressedBytes / actualCompressedSize > MaxCompressionRatio))
                {
                    return (null, "XMLTV content exceeds size or compression limits");
                }

                await decompressedStream.WriteAsync(new ReadOnlyMemory<byte>(copyBuffer, 0, bytesToRead), cancellationToken).ConfigureAwait(false);
            }

            double compressionRatio = actualCompressedSize > 0 ? (double)decompressedBytes / actualCompressedSize : 0.0;
            _logger.LogDebug(
                "Successfully decompressed XMLTV content: {CompressedBytes} bytes -> {DecompressedBytes} bytes (ratio: {Ratio:F2}:1)",
                actualCompressedSize,
                decompressedBytes,
                compressionRatio);

            return (Encoding.UTF8.GetString(decompressedStream.ToArray()), null);
        }

        await memoryStream.WriteAsync(new ReadOnlyMemory<byte>(buffer, 0, bytesRead), cancellationToken).ConfigureAwait(false);
        if (!await CopyBoundedAsync(stream, memoryStream, MaxDecompressedXmltvBytes, cancellationToken).ConfigureAwait(false))
        {
            return (null, "XMLTV content exceeds size or compression limits");
        }

        return (Encoding.UTF8.GetString(memoryStream.ToArray()), null);
    }

    private static async Task<bool> CopyBoundedAsync(Stream source, MemoryStream destination, long limit, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[81920];
        int bytesRead;
        while ((bytesRead = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (bytesRead > limit - destination.Length)
            {
                return false;
            }

            await destination.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _limit;
        private readonly bool _leaveOpen;

        public BoundedReadStream(Stream inner, long limit, bool leaveOpen)
        {
            _inner = inner;
            _limit = limit;
            _leaveOpen = leaveOpen;
        }

        public long BytesRead { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = _inner.Read(buffer, offset, count);
            Track(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Track(read);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_leaveOpen)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private void Track(int read)
        {
            if (read <= 0)
            {
                return;
            }

            if (read > _limit - BytesRead)
            {
                throw new InvalidDataException("Compressed XMLTV content exceeds the configured limit.");
            }

            BytesRead += read;
        }
    }

    private sealed class PrefixReadStream : Stream
    {
        private readonly byte[] _prefix;
        private readonly int _prefixLength;
        private readonly Stream _inner;
        private readonly bool _leaveOpen;
        private int _prefixOffset;

        public PrefixReadStream(byte[] prefix, int prefixLength, Stream inner, bool leaveOpen)
        {
            _prefix = prefix;
            _prefixLength = prefixLength;
            _inner = inner;
            _leaveOpen = leaveOpen;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int copied = CopyPrefix(buffer.AsSpan(offset, count));
            return copied > 0 ? copied : _inner.Read(buffer, offset, count);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int copied = CopyPrefix(buffer.Span);
            return copied > 0
                ? copied
                : await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_leaveOpen)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private int CopyPrefix(Span<byte> destination)
        {
            int remaining = _prefixLength - _prefixOffset;
            if (remaining <= 0 || destination.IsEmpty)
            {
                return 0;
            }

            int count = Math.Min(remaining, destination.Length);
            _prefix.AsSpan(_prefixOffset, count).CopyTo(destination);
            _prefixOffset += count;
            return count;
        }
    }
}
