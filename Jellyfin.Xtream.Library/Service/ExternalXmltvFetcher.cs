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
    /// Maximum allowed size of decompressed XMLTV content (100 MB).
    /// </summary>
    private const long MaxDecompressedXmltvBytes = 100 * 1024 * 1024;

    /// <summary>
    /// Maximum allowed compression ratio (100:1) to detect decompression bombs.
    /// </summary>
    private const double MaxCompressionRatio = 100.0;

    private readonly HttpClient _httpClient;
    private readonly ILogger<ExternalXmltvFetcher> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ExternalXmltvFetcher"/> class.
    /// </summary>
    /// <param name="logger">The logger instance.</param>
    /// <param name="httpClient">The HTTP client. If null, a default instance is created.</param>
    public ExternalXmltvFetcher(ILogger<ExternalXmltvFetcher> logger, HttpClient? httpClient = null)
    {
        _logger = logger;
        _httpClient = httpClient ?? new HttpClient();
        if (_httpClient.Timeout == TimeSpan.Zero)
        {
            _httpClient.Timeout = TimeSpan.FromSeconds(30);
        }
    }

    /// <summary>
    /// Fetches an external XMLTV source and returns the decompressed XML content as a string.
    /// Transparently detects and decompresses gzip-compressed responses.
    /// </summary>
    /// <param name="source">The external XMLTV source configuration.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The decompressed XML content, or null if fetch fails.</returns>
    public async Task<string?> FetchXmltvAsync(ExternalXmltvSource source, CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(source.SourceUrl))
            {
                source.LastFetchError = "Source URL is empty";
                return null;
            }

            _logger.LogInformation("Fetching external XMLTV source: {SourceUrl}", source.SourceUrl);

            using var response = await _httpClient.GetAsync(source.SourceUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                source.LastFetchError = $"HTTP {(int)response.StatusCode}: {response.ReasonPhrase}";
                _logger.LogWarning("Failed to fetch XMLTV source {SourceUrl}: {Error}", source.SourceUrl, source.LastFetchError);
                return null;
            }

            // Validate Content-Length header to prevent large transfers
            long compressedBytes = 0;
            if (response.Content.Headers.ContentLength.HasValue)
            {
                compressedBytes = response.Content.Headers.ContentLength.Value;
                if (compressedBytes > MaxCompressedXmltvBytes)
                {
                    source.LastFetchError = $"Content size {compressedBytes} exceeds maximum allowed {MaxCompressedXmltvBytes} bytes";
                    _logger.LogWarning("XMLTV source {SourceUrl} exceeds max compressed size: {CompressedBytes} bytes", source.SourceUrl, compressedBytes);
                    return null;
                }
            }

            using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var xml = await DecompressIfNeededAsync(contentStream, response.Content.Headers.ContentType?.MediaType, compressedBytes, cancellationToken).ConfigureAwait(false);

            source.LastFetchUtc = DateTime.UtcNow;
            source.LastFetchError = null;
            _logger.LogInformation("Successfully fetched external XMLTV source: {SourceUrl} ({BytesLength} bytes decompressed)", source.SourceUrl, xml?.Length ?? 0);

            return xml;
        }
        catch (OperationCanceledException)
        {
            source.LastFetchError = "Fetch cancelled";
            _logger.LogWarning("Fetch cancelled for XMLTV source {SourceUrl}", source.SourceUrl);
            return null;
        }
        catch (HttpRequestException ex)
        {
            source.LastFetchError = $"HTTP error: {ex.Message}";
            _logger.LogWarning(ex, "Failed to fetch XMLTV source {SourceUrl}", source.SourceUrl);
            return null;
        }
        catch (Exception ex)
        {
            source.LastFetchError = $"Error: {ex.Message}";
            _logger.LogError(ex, "Unexpected error fetching XMLTV source {SourceUrl}", source.SourceUrl);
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
    /// <param name="compressedBytes">Size of compressed content in bytes, or 0 if unknown.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The decompressed or uncompressed content as UTF-8 string.</returns>
    private async Task<string?> DecompressIfNeededAsync(
        Stream stream,
        string? contentType,
        long compressedBytes,
        CancellationToken cancellationToken)
    {
        const int gzipHeaderSize = 2;
        const byte gzipByte1 = 0x1f;
        const byte gzipByte2 = 0x8b;

        var buffer = new byte[gzipHeaderSize];
        int bytesRead = await stream.ReadAsync(new Memory<byte>(buffer), cancellationToken).ConfigureAwait(false);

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

        try
        {
            using var memoryStream = new MemoryStream();

            if (isGzip)
            {
                await memoryStream.WriteAsync(new ReadOnlyMemory<byte>(buffer, 0, bytesRead), cancellationToken).ConfigureAwait(false);
                await stream.CopyToAsync(memoryStream, 81920, cancellationToken).ConfigureAwait(false);
                memoryStream.Seek(0, SeekOrigin.Begin);

                // Check actual size of compressed data
                long actualCompressedSize = memoryStream.Length;
                if (actualCompressedSize > MaxCompressedXmltvBytes)
                {
                    throw new InvalidOperationException($"Compressed content size {actualCompressedSize} exceeds maximum allowed {MaxCompressedXmltvBytes} bytes");
                }

                using var gzipStream = new GZipStream(memoryStream, CompressionMode.Decompress);
                using var decompressedStream = new MemoryStream();

                // Monitor decompressed size to detect decompression bombs
                long decompressedBytes = 0;
                byte[] copyBuffer = new byte[81920];
                int bytesToRead;
                while ((bytesToRead = await gzipStream.ReadAsync(copyBuffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    decompressedBytes += bytesToRead;

                    // Check decompressed size limit
                    if (decompressedBytes > MaxDecompressedXmltvBytes)
                    {
                        throw new InvalidOperationException($"Decompressed content size {decompressedBytes} exceeds maximum allowed {MaxDecompressedXmltvBytes} bytes");
                    }

                    // Check compression ratio to detect decompression bombs
                    if (compressedBytes > 0 && decompressedBytes > 0)
                    {
                        double ratio = (double)decompressedBytes / compressedBytes;
                        if (ratio > MaxCompressionRatio)
                        {
                            throw new InvalidOperationException($"Compression ratio {ratio:F2}:1 exceeds maximum allowed {MaxCompressionRatio}:1 (potential decompression bomb)");
                        }
                    }

                    await decompressedStream.WriteAsync(new ReadOnlyMemory<byte>(copyBuffer, 0, bytesToRead), cancellationToken).ConfigureAwait(false);
                }

                double compressionRatio = compressedBytes > 0 ? (double)decompressedBytes / compressedBytes : 0.0;
                _logger.LogDebug(
                    "Successfully decompressed XMLTV content: {CompressedBytes} bytes -> {DecompressedBytes} bytes (ratio: {Ratio:F2}:1)",
                    actualCompressedSize,
                    decompressedBytes,
                    compressionRatio);

                return Encoding.UTF8.GetString(decompressedStream.ToArray());
            }
            else
            {
                await memoryStream.WriteAsync(new ReadOnlyMemory<byte>(buffer, 0, bytesRead), cancellationToken).ConfigureAwait(false);
                await stream.CopyToAsync(memoryStream, 81920, cancellationToken).ConfigureAwait(false);

                long uncompressedSize = memoryStream.Length;
                if (uncompressedSize > MaxDecompressedXmltvBytes)
                {
                    throw new InvalidOperationException($"Uncompressed content size {uncompressedSize} exceeds maximum allowed {MaxDecompressedXmltvBytes} bytes");
                }

                return Encoding.UTF8.GetString(memoryStream.ToArray());
            }
        }
        catch (IOException ex)
        {
            _logger.LogError(ex, "Failed to decompress XMLTV content: {Error}", ex.Message);
            return null;
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "Security validation failed during XMLTV decompression: {Error}", ex.Message);
            return null;
        }
    }
}
