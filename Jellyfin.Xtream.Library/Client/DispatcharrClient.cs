// CS0618: Legacy PluginConfiguration fields still used here; Phase 4/5 migrates to ProviderConfig.
#pragma warning disable CS0618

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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Client.Models;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

#pragma warning disable CS1591
namespace Jellyfin.Xtream.Library.Client;

/// <summary>
/// HTTP client for Dispatcharr's REST API with JWT authentication.
/// </summary>
public class DispatcharrClient : IDispatcharrClient
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<DispatcharrClient> _logger;

    private readonly ConcurrentDictionary<(string BaseUrl, string Username, string Password), AuthenticationState> _authStates;
    private readonly object _authSync;
    private readonly bool _fixedCredentials;
    private readonly string? _fixedBaseUrl;
    private Credentials _credentials = new(string.Empty, string.Empty);

    /// <summary>
    /// Initializes a new instance of the <see cref="DispatcharrClient"/> class.
    /// </summary>
    /// <param name="httpClient">The HTTP client (managed by IHttpClientFactory).</param>
    /// <param name="logger">The logger instance.</param>
    public DispatcharrClient(HttpClient httpClient, ILogger<DispatcharrClient> logger)
        : this(httpClient, logger, new ConcurrentDictionary<(string, string, string), AuthenticationState>(), new object())
    {
    }

    private DispatcharrClient(
        HttpClient httpClient,
        ILogger<DispatcharrClient> logger,
        ConcurrentDictionary<(string BaseUrl, string Username, string Password), AuthenticationState> authStates,
        object authSync,
        Credentials? credentials = null,
        string? fixedBaseUrl = null)
    {
        _httpClient = httpClient;
        _logger = logger;
        _authStates = authStates;
        _authSync = authSync;
        _fixedBaseUrl = fixedBaseUrl;
        if (credentials != null)
        {
            _credentials = credentials;
            _fixedCredentials = true;
        }
    }

    /// <inheritdoc />
    public int RequestDelayMs { get; set; }

    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <inheritdoc />
    public void Configure(string username, string password)
    {
        if (_fixedCredentials)
        {
            throw new InvalidOperationException("Credentials of a Dispatcharr session cannot be changed.");
        }

        Volatile.Write(ref _credentials, new Credentials(
            (username ?? string.Empty).Trim(),
            (password ?? string.Empty).Trim()));
    }

    /// <inheritdoc />
    public IDispatcharrClient ForConnection(string baseUrl, string username, string password)
    {
        var credentials = new Credentials((username ?? string.Empty).Trim(), (password ?? string.Empty).Trim());
        return new DispatcharrClient(_httpClient, _logger, _authStates, _authSync, credentials, NormalizeBaseUrl(baseUrl))
        {
            RequestDelayMs = RequestDelayMs,
            UtcNow = UtcNow,
        };
    }

    /// <inheritdoc />
    public async Task<DispatcharrMovieDetail?> GetMovieDetailAsync(string baseUrl, int movieId, CancellationToken cancellationToken)
    {
        try
        {
            var json = await GetAuthenticatedAsync(baseUrl, $"{baseUrl}/api/vod/movies/{movieId}/", cancellationToken).ConfigureAwait(false);
            if (json == null)
            {
                return null;
            }

            return JsonConvert.DeserializeObject<DispatcharrMovieDetail>(json);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to get Dispatcharr movie detail for ID {MovieId}", movieId);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<List<DispatcharrMovieProvider>> GetMovieProvidersAsync(string baseUrl, int movieId, CancellationToken cancellationToken)
    {
        try
        {
            var json = await GetAuthenticatedAsync(baseUrl, $"{baseUrl}/api/vod/movies/{movieId}/providers/", cancellationToken).ConfigureAwait(false);
            if (json == null)
            {
                return new List<DispatcharrMovieProvider>();
            }

            return JsonConvert.DeserializeObject<List<DispatcharrMovieProvider>>(json) ?? new List<DispatcharrMovieProvider>();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to get Dispatcharr movie providers for ID {MovieId}", movieId);
            return new List<DispatcharrMovieProvider>();
        }
    }

    /// <inheritdoc />
    public async Task<VodInfoResponse?> GetMovieProviderInfoAsync(string baseUrl, int movieId, CancellationToken cancellationToken)
    {
        try
        {
            var json = await GetAuthenticatedAsync(baseUrl, $"{baseUrl}/api/vod/movies/{movieId}/provider-info/", cancellationToken).ConfigureAwait(false);
            if (json == null)
            {
                return null;
            }

            var dto = JsonConvert.DeserializeObject<DispatcharrMovieProviderInfoDto>(json);
            if (dto == null)
            {
                return null;
            }

            return new VodInfoResponse
            {
                Info = new VodInfoDetails
                {
                    Name = dto.Name,
                    OriginalName = dto.OName,
                    Plot = !string.IsNullOrEmpty(dto.Plot) ? dto.Plot : dto.Description,
                    Cast = dto.Actors,
                    Director = dto.Director,
                    Genre = dto.Genre,
                    Country = dto.Country,
                    ReleaseDate = dto.ReleaseDate,
                    Rating = dto.Rating,
                    TmdbId = dto.TmdbId,
                    YoutubeTrailer = dto.YoutubeTrailer,
                    BackdropPaths = dto.BackdropPath ?? new List<string>(),
                    DurationSecs = dto.DurationSecs,
                    Bitrate = dto.Bitrate,
                    Video = dto.Video,
                    Audio = dto.Audio,
                },
                MovieData = new VodMovieData
                {
                    StreamId = int.TryParse(dto.StreamId, out var streamId) ? streamId : movieId,
                    Name = dto.Name ?? string.Empty,
                    ContainerExtension = dto.ContainerExtension ?? string.Empty,
                },
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to get Dispatcharr provider info for movie {MovieId}", movieId);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DispatcharrChannel>> GetChannelsAsync(string baseUrl, CancellationToken cancellationToken)
        => await GetChannelListingResultAsync(baseUrl, cancellationToken).ConfigureAwait(false)
            ?? Array.Empty<DispatcharrChannel>();

    internal async Task<IReadOnlyList<DispatcharrChannel>?> GetChannelListingResultAsync(
        string baseUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            // include_streams gives each channel the upstream streams behind it, which is what
            // carries the stream id this plugin knows the channel by.
            //
            // No paging parameter on purpose. Dispatcharr returns a bare JSON array unless "page"
            // or "page_size" is present, and sending either turns the response into
            // {count, results} and breaks this deserialize (GitHub #113).
            var json = await GetAuthenticatedAsync(
                baseUrl,
                $"{baseUrl}/api/channels/channels/?include_streams=true",
                cancellationToken).ConfigureAwait(false);
            if (json == null)
            {
                _logger.LogInformation("Dispatcharr's channel list was unavailable");
                return null;
            }

            var channels = JsonConvert.DeserializeObject<List<DispatcharrChannel>>(json);
            if (channels == null)
            {
                _logger.LogInformation("Dispatcharr returned no valid channel listing");
            }

            return channels;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Information rather than Debug: every channel silently falling back to a URL with the
            // password in it is exactly the outcome this is meant to prevent, so it should not be
            // invisible.
            _logger.LogInformation(ex, "Could not read Dispatcharr's channel list; Live TV URLs will carry credentials");
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<bool> TestConnectionAsync(string baseUrl, CancellationToken cancellationToken)
    {
        try
        {
            var state = GetAuthenticationState(baseUrl);
            var testState = new AuthenticationState(state.BaseUrl, state.Username, state.Password);
            return await LoginAsync(testState, cancellationToken).ConfigureAwait(false) != null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Dispatcharr connection test failed");
            return false;
        }
    }

    private async Task<string?> GetAuthenticatedAsync(string baseUrl, string url, CancellationToken cancellationToken)
    {
        // The base URL is passed in rather than derived from the request URL. Deriving it as
        // scheme://authority dropped any path, so a Dispatcharr behind a reverse proxy on a subpath
        // had its data calls sent to the right place and its login sent to the wrong one (#83).
        var state = GetAuthenticationState(baseUrl);
        var accessToken = await EnsureTokenAsync(state, null, cancellationToken).ConfigureAwait(false);

        if (accessToken == null)
        {
            return null;
        }

        int retryCount = 0;
        int maxRetries = 3;
        int currentDelay = 1000;
        try
        {
            var pluginConfig = Plugin.Instance.Configuration;
            maxRetries = pluginConfig.MaxRetries;
            currentDelay = pluginConfig.RetryDelayMs;
        }
        catch (Exception)
        {
            // Plugin not initialized (e.g. in tests) — use defaults
        }

        while (true)
        {
            TimeSpan? retryAfterDelay = null;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

                using var response = await RequestGate.SendAsync(
                    request.RequestUri!, RequestDelayMs, () => _httpClient.SendAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    retryAfterDelay = RequestGate.GetRetryAfterDelay(response);
                }

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    // Token rejected: renew it through the same shared path, so workers that hit
                    // this together still cause one refresh or login between them.
                    _logger.LogDebug("Dispatcharr token rejected, renewing...");
                    var rejectedToken = request.Headers.Authorization?.Parameter;
                    accessToken = await EnsureTokenAsync(state, rejectedToken, cancellationToken).ConfigureAwait(false);
                    if (accessToken == null)
                    {
                        return null;
                    }

                    // Retry with new token
                    using var retryRequest = new HttpRequestMessage(HttpMethod.Get, url);
                    retryRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                    using var retryResponse = await RequestGate.SendAsync(
                        retryRequest.RequestUri!, RequestDelayMs, () => _httpClient.SendAsync(retryRequest, cancellationToken), cancellationToken).ConfigureAwait(false);
                    if (retryResponse.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        retryAfterDelay = RequestGate.GetRetryAfterDelay(retryResponse);
                    }

                    retryResponse.EnsureSuccessStatusCode();
                    return await retryResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                }

                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests ||
                (ex.StatusCode.HasValue && (int)ex.StatusCode.Value >= 500))
            {
                var delay = RequestGate.GetRetryDelayMilliseconds(retryAfterDelay, currentDelay);
                if (ex.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    RequestGate.Pause(new Uri(url), Math.Min(delay, RequestGate.MaxHostCooldownMs));
                }

                if (retryCount >= maxRetries || retryAfterDelay > TimeSpan.FromMilliseconds(RequestGate.MaxRetryDelayMs))
                {
                    _logger.LogError("HTTP {StatusCode} after {Retries} retries for URL: {Url}", (int?)ex.StatusCode, retryCount, url);
                    throw;
                }

                _logger.LogWarning("HTTP {StatusCode} for URL: {Url}. Retry {Retry}/{MaxRetries} after {Delay}ms", (int?)ex.StatusCode, url, retryCount + 1, maxRetries, delay);

                // Same as the Xtream client: the whole host backs off, not just this request.
                if (ex.StatusCode != HttpStatusCode.TooManyRequests)
                {
                    RequestGate.Pause(new Uri(url), delay);
                }

                retryCount++;
                currentDelay = (int)Math.Min((long)currentDelay * 2, RequestGate.MaxRetryDelayMs);
            }
        }
    }

    /// <summary>
    /// Makes sure there is a usable token, starting one refresh or login when there is not and
    /// letting every other caller wait for that same one.
    /// </summary>
    /// <param name="state">The immutable connection's authentication state.</param>
    /// <param name="rejectedToken">A token Dispatcharr just answered 401 to, or null. If it is
    /// still the current one it is treated as expired; if another caller already replaced it,
    /// nothing more is done.</param>
    /// <param name="cancellationToken">Stops this caller waiting for the shared login.</param>
    private async Task<string?> EnsureTokenAsync(AuthenticationState state, string? rejectedToken, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AuthenticationFlight flight;
        bool start = false;
        lock (_authSync)
        {
            if (rejectedToken != null && string.Equals(state.AccessToken, rejectedToken, StringComparison.Ordinal))
            {
                state.TokenExpiry = DateTime.MinValue;
            }

            if (state.AccessToken != null && UtcNow() < state.TokenExpiry)
            {
                return state.AccessToken;
            }

            if (state.PendingAuth == null || state.PendingAuth.Completion.Task.IsCompleted)
            {
                state.PendingAuth = new AuthenticationFlight();
                start = true;
            }

            flight = state.PendingAuth;
            flight.Waiters++;
        }

        if (start)
        {
            _ = RunAuthenticationAsync(state, flight);
        }

        try
        {
            return await flight.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            bool lastWaiter;
            lock (_authSync)
            {
                lastWaiter = --flight.Waiters == 0;
                if (lastWaiter && ReferenceEquals(state.PendingAuth, flight))
                {
                    state.PendingAuth = null;
                }
            }

            if (lastWaiter)
            {
                if (!flight.Completion.Task.IsCompleted)
                {
                    await flight.Cancellation.CancelAsync().ConfigureAwait(false);
                }

                flight.Cancellation.Dispose();
            }
        }
    }

    private AuthenticationState GetAuthenticationState(string baseUrl)
    {
        var credentials = Volatile.Read(ref _credentials);
        var normalizedUrl = NormalizeBaseUrl(baseUrl);
        if (_fixedBaseUrl != null && !string.Equals(_fixedBaseUrl, normalizedUrl, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Dispatcharr session cannot be used with a different server.");
        }

        return _authStates.GetOrAdd(
            (normalizedUrl, credentials.Username, credentials.Password),
            key => new AuthenticationState(key.BaseUrl, key.Username, key.Password));
    }

    private static string NormalizeBaseUrl(string baseUrl)
        => new Uri(baseUrl.Trim().TrimEnd('/'), UriKind.Absolute).AbsoluteUri.TrimEnd('/');

    private async Task RunAuthenticationAsync(AuthenticationState state, AuthenticationFlight flight)
    {
        try
        {
            var token = await AuthenticateAsync(state, flight, flight.Cancellation.Token).ConfigureAwait(false);
            flight.Completion.TrySetResult(token);
        }
        catch (OperationCanceledException) when (flight.Cancellation.IsCancellationRequested)
        {
            flight.Completion.TrySetCanceled();
        }
        catch (Exception ex)
        {
            flight.Completion.TrySetException(ex);
        }
    }

    private async Task<string?> AuthenticateAsync(AuthenticationState state, AuthenticationFlight flight, CancellationToken cancellationToken)
    {
        if (state.RefreshToken != null && await RefreshTokenAsync(state, flight, cancellationToken).ConfigureAwait(false))
        {
            return state.AccessToken;
        }

        return (await LoginAsync(state, cancellationToken, flight).ConfigureAwait(false))?.Access;
    }

    // Login and refresh go through the request gate like every other call, so they wait their turn
    // and a throttled answer pauses the host instead of being retried at once.
    private async Task<HttpResponseMessage> PostAuthAsync(string url, string payload, CancellationToken cancellationToken)
    {
        var uri = new Uri(url);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await RequestGate.SendAsync(
            uri, RequestDelayMs, () => _httpClient.PostAsync(uri, content, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var delay = RequestGate.GetRetryDelayMilliseconds(RequestGate.GetRetryAfterDelay(response), AuthRetryDelayMs());
            RequestGate.Pause(uri, Math.Min(delay, RequestGate.MaxHostCooldownMs));
        }

        return response;
    }

    private static int AuthRetryDelayMs()
    {
        try
        {
            return Plugin.Instance.Configuration.RetryDelayMs;
        }
        catch (Exception)
        {
            // Plugin not initialized (e.g. in tests)
            return 1000;
        }
    }

    private async Task<DispatcharrTokenResponse?> LoginAsync(AuthenticationState state, CancellationToken cancellationToken, AuthenticationFlight? flight = null)
    {
        try
        {
            var payload = JsonConvert.SerializeObject(new { username = state.Username, password = state.Password });
            using var response = await PostAuthAsync($"{state.BaseUrl}/api/accounts/token/", payload, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Dispatcharr JWT login failed with status {StatusCode}", response.StatusCode);
                lock (_authSync)
                {
                    if (flight == null || ReferenceEquals(state.PendingAuth, flight))
                    {
                        state.AccessToken = null;
                        state.RefreshToken = null;
                    }
                }

                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var tokenResponse = JsonConvert.DeserializeObject<DispatcharrTokenResponse>(json);

            if (tokenResponse != null && !string.IsNullOrEmpty(tokenResponse.Access))
            {
                lock (_authSync)
                {
                    if (flight == null || ReferenceEquals(state.PendingAuth, flight))
                    {
                        state.AccessToken = tokenResponse.Access;
                        state.RefreshToken = tokenResponse.Refresh;
                        state.TokenExpiry = UtcNow().AddMinutes(25); // Tokens last 30 min, refresh early
                    }
                }

                _logger.LogDebug("Dispatcharr JWT login successful");
            }

            return tokenResponse;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Dispatcharr JWT login failed");
            lock (_authSync)
            {
                if (flight == null || ReferenceEquals(state.PendingAuth, flight))
                {
                    state.AccessToken = null;
                    state.RefreshToken = null;
                }
            }

            return null;
        }
    }

    private async Task<bool> RefreshTokenAsync(AuthenticationState state, AuthenticationFlight flight, CancellationToken cancellationToken)
    {
        if (state.RefreshToken == null)
        {
            return false;
        }

        try
        {
            var payload = JsonConvert.SerializeObject(new { refresh = state.RefreshToken });
            using var response = await PostAuthAsync($"{state.BaseUrl}/api/accounts/token/refresh/", payload, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug("Dispatcharr token refresh failed with status {StatusCode}", response.StatusCode);
                lock (_authSync)
                {
                    if (ReferenceEquals(state.PendingAuth, flight))
                    {
                        state.RefreshToken = null;
                    }
                }

                return false;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var tokenResponse = JsonConvert.DeserializeObject<DispatcharrTokenResponse>(json);

            if (tokenResponse != null && !string.IsNullOrEmpty(tokenResponse.Access))
            {
                lock (_authSync)
                {
                    if (ReferenceEquals(state.PendingAuth, flight))
                    {
                        state.AccessToken = tokenResponse.Access;
                        state.TokenExpiry = UtcNow().AddMinutes(4);
                    }
                }

                _logger.LogDebug("Dispatcharr token refreshed successfully");
                return true;
            }

            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Dispatcharr token refresh failed");
            lock (_authSync)
            {
                if (ReferenceEquals(state.PendingAuth, flight))
                {
                    state.RefreshToken = null;
                }
            }

            return false;
        }
    }

    private sealed class Credentials(string username, string password)
    {
        public string Username { get; } = username;

        public string Password { get; } = password;
    }

    private sealed class AuthenticationState(string baseUrl, string username, string password)
    {
        public string BaseUrl { get; } = baseUrl;

        public string Username { get; } = username;

        public string Password { get; } = password;

        public string? AccessToken { get; set; }

        public string? RefreshToken { get; set; }

        public DateTime TokenExpiry { get; set; }

        public AuthenticationFlight? PendingAuth { get; set; }
    }

    private sealed class AuthenticationFlight
    {
        public CancellationTokenSource Cancellation { get; } = new();

        public TaskCompletionSource<string?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Waiters { get; set; }
    }
}
