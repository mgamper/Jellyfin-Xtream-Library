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
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Xtream.Library.Client;

/// <summary>
/// Spaces requests to one host, across every worker and every client instance (GitHub #122).
/// <para>
/// Request Delay used to be a pause each worker took after its own response, so with Sync
/// Parallelism at 10 there were ten independent loops and nothing bounded the total: 50 ms
/// allowed up to 200 requests a second, enough to get a provider to block the caller. The
/// setting is documented as the gap between API requests, and this is what makes it one.
/// </para>
/// <para>
/// Keyed by host rather than held on the client, because the clients are typed HttpClients and
/// every consumer gets its own instance. With Dispatcharr Mode on, the Xtream and Dispatcharr
/// clients also reach the same host, and the provider sees both.
/// </para>
/// </summary>
internal static class RequestGate
{
    internal const int MaxRetryDelayMs = 60000;
    internal const int MaxHostCooldownMs = 3600000;

    private static readonly ConcurrentDictionary<string, Slot> Slots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets how a wait is slept, for tests only. A test replaces it to make timers fire late, the
    /// way they do on a loaded machine, which is the condition that exposed the burst. Async-local
    /// so a replacement reaches only the calls started from that test.
    /// </summary>
    internal static AsyncLocal<Func<TimeSpan, CancellationToken, Task>?> SleepOverride { get; } = new();

    /// <summary>
    /// Starts a request when its host is ready, then awaits its response outside the host lock.
    /// </summary>
    /// <param name="uri">The request address; only its host and port are used.</param>
    /// <param name="delayMs">Minimum gap between request starts to this host.</param>
    /// <param name="start">Starts the request without waiting for its response.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <typeparam name="T">The response type.</typeparam>
    /// <returns>The response from the started request.</returns>
    public static async Task<T> SendAsync<T>(Uri uri, int delayMs, Func<Task<T>> start, CancellationToken cancellationToken)
    {
        var slot = Slots.GetOrAdd(uri.Authority, _ => new Slot());

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TimeSpan wait = default;
            Task<T>? pending = null;
            lock (slot)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var now = DateTime.UtcNow;
                var policyStart = slot.LastStartUtc.AddMilliseconds(Math.Max(delayMs, 0));
                var nextStart = slot.NextStartUtc > policyStart ? slot.NextStartUtc : policyStart;
                if (nextStart <= now)
                {
                    try
                    {
                        pending = start();
                    }
                    finally
                    {
                        // Measure from dispatch, not admission: the caller can be descheduled
                        // between claiming a turn and entering HttpClient.
                        slot.LastStartUtc = DateTime.UtcNow;
                        var next = slot.LastStartUtc.AddMilliseconds(Math.Max(delayMs, 0));
                        if (next > slot.NextStartUtc)
                        {
                            slot.NextStartUtc = next;
                        }
                    }
                }
                else
                {
                    wait = nextStart - now;
                }
            }

            if (pending != null)
            {
                return await pending.ConfigureAwait(false);
            }

            var sleep = SleepOverride.Value ?? Task.Delay;
            await sleep(wait, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Holds every request to <paramref name="uri"/>'s host back for <paramref name="pauseMs"/>.
    /// A provider answering 429 is refusing the caller, not one request, so the other workers
    /// sending at full rate while one of them backs off would keep the refusal going.
    /// </summary>
    /// <param name="uri">The request address; only its host and port are used.</param>
    /// <param name="pauseMs">How long no request to that host may start.</param>
    public static void Pause(Uri uri, int pauseMs)
    {
        var slot = Slots.GetOrAdd(uri.Authority, _ => new Slot());
        lock (slot)
        {
            var until = DateTime.UtcNow.AddMilliseconds(Math.Max(pauseMs, 0));
            if (until > slot.NextStartUtc)
            {
                slot.NextStartUtc = until;
            }
        }
    }

    internal static TimeSpan? GetRetryAfterDelay(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        return retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow);
    }

    internal static int GetRetryDelayMilliseconds(TimeSpan? retryAfter, int fallbackMs)
    {
        var requestedMs = Math.Ceiling(Math.Max(0, retryAfter?.TotalMilliseconds ?? 0));
        return Math.Max(fallbackMs, (int)Math.Min(requestedMs, MaxHostCooldownMs));
    }

    private sealed class Slot
    {
        public DateTime NextStartUtc { get; set; }

        public DateTime LastStartUtc { get; set; }
    }
}
