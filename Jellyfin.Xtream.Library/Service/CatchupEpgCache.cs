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
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Holds one channel's EPG for as long as someone is browsing it, and the provider's clock offset
/// (GitHub #108).
/// <para>
/// Catch-up fetches EPG one channel at a time, and only when a user opens that channel. The whole
/// browse is shaped around avoiding the alternative: a provider with 5000 channels would need 5000
/// requests to draw a screen whose channels nobody has opened yet. One request per channel opened
/// is the cost, and this cache is what stops paging between days repeating it.
/// </para>
/// </summary>
public sealed class CatchupEpgCache
{
    /// <summary>
    /// Ceiling on remembered channels. A scripted walk of a large provider would otherwise grow
    /// this without bound.
    /// </summary>
    internal const int MaxEntries = 512;

    private static readonly TimeSpan ClockTtl = TimeSpan.FromHours(6);

    private readonly IXtreamClient _client;
    private readonly ILogger<CatchupEpgCache> _logger;
    private readonly ConcurrentDictionary<(string ProviderKey, int StreamId), CacheEntry> _programmes = new();
    private readonly ConcurrentDictionary<string, ClockCacheEntry> _clocks = new(StringComparer.Ordinal);
    private readonly object _programmeFlightsLock = new();
    private readonly Dictionary<(string ProviderKey, int StreamId), CatchupFlight<IReadOnlyList<EpgProgram>>> _programmeFlights = new();
    private readonly object _clockFlightsLock = new();
    private readonly Dictionary<string, CatchupFlight<ProviderClock>> _clockFlights = new(StringComparer.Ordinal);
    private readonly object _cacheGenerationLock = new();
    private readonly TimeProvider _timeProvider;
    private long _generation;

    /// <summary>
    /// Initializes a new instance of the <see cref="CatchupEpgCache"/> class.
    /// </summary>
    /// <param name="client">The Xtream client.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="timeProvider">Clock source for cache timestamps.</param>
    public CatchupEpgCache(IXtreamClient client, ILogger<CatchupEpgCache> logger, TimeProvider? timeProvider = null)
    {
        _client = client;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Builds the cache key for one channel.
    /// </summary>
    /// <param name="providerKey">Stable identity of the provider.</param>
    /// <param name="streamId">Xtream live stream id.</param>
    /// <returns>The provider-qualified key.</returns>
    internal static (string ProviderKey, int StreamId) CacheKey(string providerKey, int streamId)
        => (providerKey, streamId);

    /// <summary>
    /// Whether a cached entry has aged out.
    /// <para>
    /// A timestamp in the future means the clock moved, not that the entry is infinitely old, so
    /// it counts as fresh. Same reasoning as the snapshot refresh check.
    /// </para>
    /// </summary>
    /// <param name="fetchedAtUtc">When the entry was stored.</param>
    /// <param name="nowUtc">The current instant.</param>
    /// <param name="ttlMinutes">Lifetime in minutes.</param>
    /// <returns>True when it should be refetched.</returns>
    internal static bool IsExpired(DateTime fetchedAtUtc, DateTime nowUtc, int ttlMinutes)
    {
        if (fetchedAtUtc > nowUtc)
        {
            return false;
        }

        return nowUtc - fetchedAtUtc > TimeSpan.FromMinutes(Math.Max(1, ttlMinutes));
    }

    /// <summary>
    /// The EPG for one channel, fetched if it is not already held.
    /// <para>
    /// Returns the whole window the provider gave, not a slice: the caller decides which day it
    /// wants, so browsing seven days of one channel costs one request rather than seven.
    /// </para>
    /// </summary>
    /// <param name="providerIndex">Index into the configured providers.</param>
    /// <param name="providerKey">Stable identity of the provider at that index.</param>
    /// <param name="connection">The captured provider connection.</param>
    /// <param name="streamId">Xtream live stream id.</param>
    /// <param name="ttlMinutes">How long an entry stays usable.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The channel's programmes, empty when the provider had none to give.</returns>
    public async Task<IReadOnlyList<EpgProgram>> GetProgrammesAsync(
        int providerIndex,
        string providerKey,
        ConnectionInfo connection,
        int streamId,
        int ttlMinutes,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        cancellationToken.ThrowIfCancellationRequested();
        var key = CacheKey(providerKey, streamId);
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;

        if (_programmes.TryGetValue(key, out var cached)
            && !IsExpired(cached.FetchedUtc, nowUtc, ttlMinutes))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return cached.Programmes;
        }

        CatchupFlight<IReadOnlyList<EpgProgram>> flight;
        bool startFlight = false;
        lock (_cacheGenerationLock)
        {
            lock (_programmeFlightsLock)
            {
                if (_programmeFlights.TryGetValue(key, out flight!)
                    && flight.Generation == Volatile.Read(ref _generation)
                    && !flight.Task.IsCompleted)
                {
                    flight.Waiters++;
                }
                else
                {
                    if (flight != null)
                    {
                        _programmeFlights.Remove(key);
                    }

                    var operation = new CancellationTokenSource();
                    flight = new CatchupFlight<IReadOnlyList<EpgProgram>>(operation);
                    flight.Generation = Volatile.Read(ref _generation);
                    _programmeFlights.Add(key, flight);
                    flight.Waiters++;
                    startFlight = true;
                }
            }
        }

        if (startFlight)
        {
            _ = RunFlightAsync(
                flight,
                () => FetchProgrammesAsync(providerIndex, key, connection, streamId, flight, flight.Cancellation.Token));
        }

        try
        {
            var programmes = await flight.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            Evict();
            cancellationToken.ThrowIfCancellationRequested();
            return programmes;
        }
        finally
        {
            await ReleaseFlightAsync(
                _programmeFlightsLock,
                key,
                flight,
                _programmeFlights).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<EpgProgram>> FetchProgrammesAsync(
        int providerIndex,
        (string ProviderKey, int StreamId) key,
        ConnectionInfo connection,
        int streamId,
        CatchupFlight<IReadOnlyList<EpgProgram>> flight,
        CancellationToken cancellationToken)
    {
        try
        {
            var listings = await _client.GetSimpleDataTableAsync(connection, streamId, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (listings == null)
            {
                throw new HttpRequestException("Provider catch-up EPG returned no usable response.");
            }

            var programmes = listings.Listings ?? new List<EpgProgram>();
            flight.Successful = true;
            Evict();
            lock (_cacheGenerationLock)
            {
                if (flight.Generation == Volatile.Read(ref _generation))
                {
                    _programmes[key] = new CacheEntry(programmes, _timeProvider.GetUtcNow().UtcDateTime);
                }
            }

            return programmes;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Information, not Debug: an empty catch-up folder with nothing in the log is the
            // report that cannot be answered.
            _logger.LogInformation(
                ex,
                "No catch-up guide for provider {Provider} channel {StreamId}; its folders will be empty",
                providerIndex,
                streamId);
            return new List<EpgProgram>();
        }
    }

    /// <summary>
    /// The provider's clock offset, measured once and then held.
    /// </summary>
    /// <param name="providerIndex">Index into the configured providers.</param>
    /// <param name="providerKey">Stable identity of the provider at that index.</param>
    /// <param name="connection">The captured provider connection.</param>
    /// <param name="atUtc">The instant the offset is wanted for.</param>
    /// <param name="manualShiftMinutes">User correction.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The offset and where it came from.</returns>
    public async Task<ProviderClock> GetClockAsync(
        int providerIndex,
        string providerKey,
        ConnectionInfo connection,
        DateTimeOffset atUtc,
        int manualShiftMinutes,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        cancellationToken.ThrowIfCancellationRequested();
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        if (_clocks.TryGetValue(providerKey, out var held)
            && held.ManualShiftMinutes == manualShiftMinutes
            && nowUtc - held.FetchedUtc < ClockTtl)
        {
            return held.Clock;
        }

        CatchupFlight<ProviderClock> flight;
        bool startFlight = false;
        lock (_cacheGenerationLock)
        {
            lock (_clockFlightsLock)
            {
                if (_clockFlights.TryGetValue(providerKey, out flight!)
                    && flight.Generation == Volatile.Read(ref _generation)
                    && !flight.Task.IsCompleted)
                {
                    flight.Waiters++;
                }
                else
                {
                    if (flight != null)
                    {
                        _clockFlights.Remove(providerKey);
                    }

                    var operation = new CancellationTokenSource();
                    flight = new CatchupFlight<ProviderClock>(operation);
                    flight.Generation = Volatile.Read(ref _generation);
                    _clockFlights.Add(providerKey, flight);
                    flight.Waiters++;
                    startFlight = true;
                }
            }
        }

        if (startFlight)
        {
            _ = RunFlightAsync(
                flight,
                () => FetchClockAsync(providerIndex, providerKey, connection, atUtc, manualShiftMinutes, flight, flight.Cancellation.Token));
        }

        try
        {
            var clock = await flight.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return clock;
        }
        finally
        {
            await ReleaseFlightAsync(
                _clockFlightsLock,
                providerKey,
                flight,
                _clockFlights).ConfigureAwait(false);
        }
    }

    private async Task<ProviderClock> FetchClockAsync(
        int providerIndex,
        string providerKey,
        ConnectionInfo connection,
        DateTimeOffset atUtc,
        int manualShiftMinutes,
        CatchupFlight<ProviderClock> flight,
        CancellationToken cancellationToken)
    {
        try
        {
            var info = await _client.GetUserAndServerInfoAsync(connection, cancellationToken).ConfigureAwait(false);
            var clock = CatchupClock.Resolve(
                info.ServerInfo.ServerTimeUtc,
                info.ServerInfo.ServerTimeLocalRaw,
                info.ServerInfo.Timezone,
                atUtc,
                manualShiftMinutes);
            flight.Successful = true;
            lock (_cacheGenerationLock)
            {
                if (flight.Generation == Volatile.Read(ref _generation))
                {
                    _clocks[providerKey] = new ClockCacheEntry(clock, _timeProvider.GetUtcNow().UtcDateTime, manualShiftMinutes);
                }
            }

            _logger.LogInformation(
                "Catch-up: provider {Provider} clock is UTC{Offset} (source: {Source}, manual correction {Shift} min)",
                providerIndex,
                clock.Offset,
                clock.Source,
                manualShiftMinutes);
            return clock;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the clock of provider {Provider}; assuming UTC for catch-up", providerIndex);
            var clock = CatchupClock.Resolve(default, null, null, atUtc, manualShiftMinutes);
            _logger.LogInformation(
                "Catch-up: provider {Provider} clock is UTC{Offset} (source: {Source}, manual correction {Shift} min)",
                providerIndex,
                clock.Offset,
                clock.Source,
                manualShiftMinutes);
            return clock;
        }
    }

    /// <summary>
    /// Drops everything held, for when the configuration changes underneath.
    /// </summary>
    public void Invalidate()
    {
        CatchupFlight<IReadOnlyList<EpgProgram>>[] programmeFlights;
        CatchupFlight<ProviderClock>[] clockFlights;
        lock (_cacheGenerationLock)
        {
            Interlocked.Increment(ref _generation);
            _programmes.Clear();
            _clocks.Clear();

            lock (_programmeFlightsLock)
            {
                programmeFlights = _programmeFlights.Values.ToArray();
                _programmeFlights.Clear();
            }

            lock (_clockFlightsLock)
            {
                clockFlights = _clockFlights.Values.ToArray();
                _clockFlights.Clear();
            }
        }

        foreach (var flight in programmeFlights)
        {
            _ = flight.Cancellation.CancelAsync();
        }

        foreach (var flight in clockFlights)
        {
            _ = flight.Cancellation.CancelAsync();
        }
    }

    private void Evict()
    {
        if (_programmes.Count < MaxEntries)
        {
            return;
        }

        foreach (var stale in _programmes.OrderBy(e => e.Value.FetchedUtc).Take(_programmes.Count - MaxEntries + 1).ToList())
        {
            _programmes.TryRemove(stale.Key, out _);
        }
    }

    private static async Task RunFlightAsync<T>(
        CatchupFlight<T> flight,
        Func<Task<T>> operation)
    {
        try
        {
            var result = await operation().ConfigureAwait(false);
            flight.SetResult(result);
        }
        catch (OperationCanceledException ex)
        {
            flight.SetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            flight.SetException(ex);
        }
    }

    private static async Task ReleaseFlightAsync<TKey, T>(
        object lockObject,
        TKey key,
        CatchupFlight<T> flight,
        Dictionary<TKey, CatchupFlight<T>> flights)
        where TKey : notnull
    {
        bool lastWaiter;
        lock (lockObject)
        {
            flight.Waiters--;
            lastWaiter = flight.Waiters == 0;
            if (lastWaiter && flights.TryGetValue(key, out var current) && ReferenceEquals(current, flight))
            {
                flights.Remove(key);
            }
        }

        if (lastWaiter && !flight.Task.IsCompleted)
        {
            await flight.Cancellation.CancelAsync().ConfigureAwait(false);
        }

        if (lastWaiter)
        {
            flight.Cancellation.Dispose();
        }
    }

    private readonly record struct CacheEntry(IReadOnlyList<EpgProgram> Programmes, DateTime FetchedUtc);

    private readonly record struct ClockCacheEntry(ProviderClock Clock, DateTime FetchedUtc, int ManualShiftMinutes);

    private sealed class CatchupFlight<T>
    {
        private readonly TaskCompletionSource<T> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _waiters;

        private bool _successful;
        private long _generation;

        internal CatchupFlight(CancellationTokenSource cancellation)
        {
            Cancellation = cancellation;
        }

        internal CancellationTokenSource Cancellation { get; }

        internal Task<T> Task => _completion.Task;

        internal int Waiters
        {
            get => _waiters;
            set => _waiters = value;
        }

        internal bool Successful
        {
            get => _successful;
            set => _successful = value;
        }

        internal long Generation
        {
            get => _generation;
            set => _generation = value;
        }

        internal void SetResult(T result) => _completion.TrySetResult(result);

        internal void SetCanceled(CancellationToken cancellationToken)
            => _completion.TrySetCanceled(cancellationToken);

        internal void SetException(Exception exception) => _completion.TrySetException(exception);
    }
}
