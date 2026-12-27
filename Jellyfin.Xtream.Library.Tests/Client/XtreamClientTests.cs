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

using FluentAssertions;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Tests.Helpers;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Client;

public class XtreamClientTests : IDisposable
{
    // A non-empty answer: an empty "[]" is now retried, so tests that only need "the provider
    // answered" must not use it.
    private const string OneCategoryJson = "[{\"category_id\":\"1\",\"category_name\":\"Movies\",\"parent_id\":0}]";

    private readonly HttpClient _httpClient;
    private readonly Mock<ILogger<XtreamClient>> _mockLogger;
    private readonly XtreamClient _client;

    public XtreamClientTests()
    {
        _httpClient = new HttpClient();
        _mockLogger = new Mock<ILogger<XtreamClient>>();
        _client = new XtreamClient(_httpClient, _mockLogger.Object);
    }

    public void Dispose()
    {
        // HttpClient is managed by factory in production; dispose directly in tests
        _httpClient.Dispose();
        GC.SuppressFinalize(this);
    }

    #region UpdateUserAgent Tests

    [Fact]
    public void UpdateUserAgent_NullAgent_SetsDefaultAgent()
    {
        _client.UpdateUserAgent(null);

        var userAgent = _httpClient.DefaultRequestHeaders.UserAgent.ToString();
        userAgent.Should().Contain("Jellyfin.Xtream.Library");
    }

    [Fact]
    public void UpdateUserAgent_EmptyString_SetsDefaultAgent()
    {
        _client.UpdateUserAgent(string.Empty);

        var userAgent = _httpClient.DefaultRequestHeaders.UserAgent.ToString();
        userAgent.Should().Contain("Jellyfin.Xtream.Library");
    }

    [Fact]
    public void UpdateUserAgent_WhitespaceString_SetsDefaultAgent()
    {
        _client.UpdateUserAgent("   ");

        var userAgent = _httpClient.DefaultRequestHeaders.UserAgent.ToString();
        userAgent.Should().Contain("Jellyfin.Xtream.Library");
    }

    [Fact]
    public void UpdateUserAgent_CustomString_SetsCustomAgent()
    {
        const string customAgent = "CustomPlayer/1.0";

        _client.UpdateUserAgent(customAgent);

        _httpClient.DefaultRequestHeaders.TryGetValues("User-Agent", out var values);
        values.Should().Contain(customAgent);
    }

    [Fact]
    public void UpdateUserAgent_CalledTwice_ClearsPreviousAgent()
    {
        _client.UpdateUserAgent("FirstAgent/1.0");
        _client.UpdateUserAgent("SecondAgent/1.0");

        _httpClient.DefaultRequestHeaders.TryGetValues("User-Agent", out var values);
        var agentList = values?.ToList();
        agentList.Should().NotBeNull();
        agentList!.Should().HaveCount(1);
        agentList.Should().Contain("SecondAgent/1.0");
    }

    #endregion

    #region Credential-free URL Tests

    [Fact]
    public async Task GetVodCategoryAsync_EmptyCredentials_OmitsCredentialsFromUrl()
    {
        Uri? capturedUri = null;
        var handler = new CapturingHttpMessageHandler(request =>
        {
            capturedUri = request.RequestUri;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(OneCategoryJson, System.Text.Encoding.UTF8, "application/json"),
            };
        });
        var client = new XtreamClient(new HttpClient(handler), _mockLogger.Object);
        client.UpdateUserAgent(null);
        var connectionInfo = new ConnectionInfo("http://test.example.com", string.Empty, string.Empty);

        await client.GetVodCategoryAsync(connectionInfo, CancellationToken.None);

        capturedUri.Should().NotBeNull();
        capturedUri!.Query.Should().NotContain("username=");
        capturedUri.Query.Should().NotContain("password=");
        capturedUri.Query.Should().Contain("action=get_vod_categories");
    }

    [Fact]
    public async Task GetVodCategoryAsync_WithCredentials_IncludesCredentialsInUrl()
    {
        Uri? capturedUri = null;
        var handler = new CapturingHttpMessageHandler(request =>
        {
            capturedUri = request.RequestUri;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(OneCategoryJson, System.Text.Encoding.UTF8, "application/json"),
            };
        });
        var client = new XtreamClient(new HttpClient(handler), _mockLogger.Object);
        client.UpdateUserAgent(null);
        var connectionInfo = new ConnectionInfo("http://test.example.com", "myuser", "mypass");

        await client.GetVodCategoryAsync(connectionInfo, CancellationToken.None);

        capturedUri.Should().NotBeNull();
        capturedUri!.Query.Should().Contain("username=myuser");
        capturedUri.Query.Should().Contain("password=mypass");
    }

    #endregion

    #region ConnectionInfo Tests

    [Fact]
    public void ConnectionInfo_Constructor_SetsProperties()
    {
        var info = new ConnectionInfo("http://example.com", "user", "pass");

        info.BaseUrl.Should().Be("http://example.com");
        info.UserName.Should().Be("user");
        info.Password.Should().Be("pass");
    }

    [Fact]
    public void ConnectionInfo_ToString_MasksPassword()
    {
        var info = new ConnectionInfo("http://example.com", "user", "pass");

        info.ToString().Should().Be("http://example.com user:***");
    }

    [Fact]
    public void ConnectionInfo_PropertiesAreMutable()
    {
        var info = new ConnectionInfo("http://example.com", "user", "pass");

        info.BaseUrl = "http://new.com";
        info.UserName = "newuser";
        info.Password = "newpass";

        info.BaseUrl.Should().Be("http://new.com");
        info.UserName.Should().Be("newuser");
        info.Password.Should().Be("newpass");
    }

    #endregion

    #region Timeout Tests

    [Fact]
    public void Timeout_DefaultsToFiveMinutes()
    {
        _client.Timeout.Should().Be(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task GetVodCategoryAsync_ResponseSlowerThanTimeout_ThrowsTimeoutException()
    {
        var handler = new DelayingHttpMessageHandler(_ => TimeSpan.FromSeconds(30));
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object)
        {
            Timeout = TimeSpan.FromMilliseconds(50),
            MaxRetries = 0,
        };
        client.UpdateUserAgent(null);
        var connectionInfo = new ConnectionInfo("http://test.example.com", "user", "secret");

        var act = () => client.GetVodCategoryAsync(connectionInfo, CancellationToken.None);

        // A bare TaskCanceledException is what users see today and it reads as "cancelled",
        // not "too slow". The timeout must surface as a timeout.
        await act.Should().ThrowAsync<TimeoutException>();
        handler.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task GetVodCategoryAsync_TimesOutThenSucceeds_RetriesAndReturnsContent()
    {
        // First two attempts exceed the timeout, the third answers immediately.
        var handler = new DelayingHttpMessageHandler(
            attempt => attempt <= 2 ? TimeSpan.FromSeconds(30) : TimeSpan.Zero,
            body: OneCategoryJson);
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object)
        {
            Timeout = TimeSpan.FromMilliseconds(50),
            MaxRetries = 3,
            RetryDelayMs = 1,
        };
        client.UpdateUserAgent(null);
        var connectionInfo = new ConnectionInfo("http://test.example.com", "user", "secret");

        var result = await client.GetVodCategoryAsync(connectionInfo, CancellationToken.None);

        // The answer has to carry content: an empty list is retried too, so "[]" here would
        // make the client ask a fourth time.
        result.Should().ContainSingle().Which.CategoryName.Should().Be("Movies");
        handler.Attempts.Should().Be(3);
    }

    [Fact]
    public async Task GetVodCategoryAsync_EmptyThenContent_RetriesAndReturnsContent()
    {
        // The provider answers "[]" twice, then the real list.
        var handler = new SequencedHttpMessageHandler(attempt => attempt <= 2 ? "[]" : OneCategoryJson);
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object)
        {
            MaxRetries = 3,
            RetryDelayMs = 1,
        };
        client.UpdateUserAgent(null);
        var connectionInfo = new ConnectionInfo("http://test.example.com", "user", "secret");

        var result = await client.GetVodCategoryAsync(connectionInfo, CancellationToken.None);

        result.Should().ContainSingle().Which.CategoryName.Should().Be("Movies");
        handler.Attempts.Should().Be(3);
    }

    [Fact]
    public async Task GetVodCategoryAsync_AlwaysEmpty_RetriesThenReturnsEmptyList()
    {
        // An empty list can be the truth (empty category), so running out of retries returns it
        // rather than failing the whole fetch.
        var handler = new SequencedHttpMessageHandler(_ => "[]");
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object)
        {
            MaxRetries = 2,
            RetryDelayMs = 1,
        };
        client.UpdateUserAgent(null);
        var connectionInfo = new ConnectionInfo("http://test.example.com", "user", "secret");

        var result = await client.GetVodCategoryAsync(connectionInfo, CancellationToken.None);

        result.Should().BeEmpty();
        handler.Attempts.Should().Be(3); // first request + 2 retries
    }

    [Fact]
    public async Task GetVodCategoryAsync_EmptyWithRetriesDisabled_ReturnsEmptyListWithoutRetrying()
    {
        var handler = new SequencedHttpMessageHandler(_ => "[]");
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object)
        {
            MaxRetries = 0,
        };
        client.UpdateUserAgent(null);
        var connectionInfo = new ConnectionInfo("http://test.example.com", "user", "secret");

        var result = await client.GetVodCategoryAsync(connectionInfo, CancellationToken.None);

        result.Should().BeEmpty();
        handler.Attempts.Should().Be(1);
    }

    [Theory]
    [InlineData("[ ]")]
    [InlineData("  []\n")]
    public async Task GetVodCategoryAsync_EmptyArrayWithWhitespace_IsRetried(string emptyBody)
    {
        var handler = new SequencedHttpMessageHandler(attempt => attempt == 1 ? emptyBody : OneCategoryJson);
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object)
        {
            MaxRetries = 3,
            RetryDelayMs = 1,
        };
        client.UpdateUserAgent(null);
        var connectionInfo = new ConnectionInfo("http://test.example.com", "user", "secret");

        var result = await client.GetVodCategoryAsync(connectionInfo, CancellationToken.None);

        result.Should().HaveCount(1);
        handler.Attempts.Should().Be(2);
    }

    [Fact]
    public async Task GetSeriesStreamsBySeriesAsync_ArrayResponseIsRejected()
    {
        var handler = new SequencedHttpMessageHandler(_ => "[{}]");
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object) { MaxRetries = 0 };
        client.UpdateUserAgent(null);
        var connection = new ConnectionInfo("http://test.example.com", "user", "secret");

        var act = () => client.GetSeriesStreamsBySeriesAsync(connection, 1, CancellationToken.None);

        await act.Should().ThrowAsync<Newtonsoft.Json.JsonException>();
        handler.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task GetVodCategoryAsync_CallerCancels_DoesNotRetry()
    {
        using var cts = new CancellationTokenSource();
        var handler = new DelayingHttpMessageHandler(_ => TimeSpan.FromSeconds(30), onRequest: cts.Cancel);
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object)
        {
            Timeout = TimeSpan.FromSeconds(30),
            MaxRetries = 3,
            RetryDelayMs = 1,
        };
        client.UpdateUserAgent(null);
        var connectionInfo = new ConnectionInfo("http://test.example.com", "user", "secret");

        var act = () => client.GetVodCategoryAsync(connectionInfo, cts.Token);

        // Caller-driven cancellation must propagate, not be retried as if it were a timeout.
        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task GetVodCategoryAsync_CancellationFromElsewhere_IsNotRelabelledAsTimeout()
    {
        // Only our own timeout token firing counts as a timeout. A cancellation from any other
        // source (transport, handler, an HttpClient ceiling we failed to lift) must not be
        // retried and then reported as "the provider was too slow", which sends people looking
        // in the wrong place.
        var handler = new ThrowingHttpMessageHandler(() => new TaskCanceledException("transport went away"));
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object)
        {
            Timeout = TimeSpan.FromMinutes(5),
            MaxRetries = 3,
            RetryDelayMs = 1,
        };
        client.UpdateUserAgent(null);
        var connectionInfo = new ConnectionInfo("http://test.example.com", "user", "secret");

        var act = () => client.GetVodCategoryAsync(connectionInfo, CancellationToken.None);

        await act.Should().ThrowAsync<TaskCanceledException>();
        handler.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task GetXmltvAsync_CallerCancels_Propagates()
    {
        using var cts = new CancellationTokenSource();
        var handler = new DelayingHttpMessageHandler(_ => TimeSpan.FromSeconds(30), onRequest: cts.Cancel);
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object) { Timeout = TimeSpan.FromSeconds(30) };
        client.UpdateUserAgent(null);
        var connectionInfo = new ConnectionInfo("http://test.example.com", "user", "secret");

        var act = () => client.GetXmltvAsync(connectionInfo, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task GetSimpleDataTableAsync_CallerCancels_Propagates()
    {
        using var cts = new CancellationTokenSource();
        var handler = new DelayingHttpMessageHandler(_ => TimeSpan.FromSeconds(30), onRequest: cts.Cancel);
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object) { Timeout = TimeSpan.FromSeconds(30) };
        client.UpdateUserAgent(null);
        var connectionInfo = new ConnectionInfo("http://test.example.com", "user", "secret");

        var act = () => client.GetSimpleDataTableAsync(connectionInfo, 1, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task EpgMethods_OrdinaryProviderFailure_ReturnNull()
    {
        var handler = new CapturingHttpMessageHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object) { MaxRetries = 0 };
        client.UpdateUserAgent(null);
        var connectionInfo = new ConnectionInfo("http://test.example.com", "user", "secret");

        var xmltv = await client.GetXmltvAsync(connectionInfo, CancellationToken.None);
        var simpleTable = await client.GetSimpleDataTableAsync(connectionInfo, 1, CancellationToken.None);

        xmltv.Should().BeNull();
        simpleTable.Should().BeNull();
    }

    [Fact]
    public async Task LiveRequests_UsePerConnectionRetryPoliciesOnTheSameClient()
    {
        var counts = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        var handler = new CapturingHttpMessageHandler(request =>
        {
            counts.AddOrUpdate(request.RequestUri!.Host, 1, (_, count) => count + 1);
            return new HttpResponseMessage(System.Net.HttpStatusCode.BadGateway);
        });
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object) { MaxRetries = 5, RetryDelayMs = 1 };
        client.UpdateUserAgent();
        var first = new ConnectionInfo("http://policy-one.test", "u", "p")
        {
            RequestPolicy = new XtreamRequestPolicy(0, 0, 0, TimeSpan.FromSeconds(5)),
        };
        var second = new ConnectionInfo("http://policy-two.test", "u", "p")
        {
            RequestPolicy = new XtreamRequestPolicy(0, 1, 0, TimeSpan.FromSeconds(5)),
        };

        var firstRequest = client.GetLiveCategoryAsync(first, CancellationToken.None);
        var secondRequest = client.GetLiveCategoryAsync(second, CancellationToken.None);
        await FluentActions.Awaiting(() => firstRequest).Should().ThrowAsync<HttpRequestException>();
        await FluentActions.Awaiting(() => secondRequest).Should().ThrowAsync<HttpRequestException>();

        counts["policy-one.test"].Should().Be(1);
        counts["policy-two.test"].Should().Be(2);
    }

    [Fact]
    public async Task LiveRequest_ForbiddenIsNotRetried()
    {
        var attempts = 0;
        var handler = new CapturingHttpMessageHandler(_ =>
        {
            Interlocked.Increment(ref attempts);
            return new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden);
        });
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object);
        client.UpdateUserAgent();
        var connection = new ConnectionInfo("http://forbidden.test", "u", "p")
        {
            RequestPolicy = new XtreamRequestPolicy(0, 3, 0, TimeSpan.FromSeconds(5)),
        };

        await FluentActions.Awaiting(() => client.GetLiveCategoryAsync(connection, CancellationToken.None))
            .Should().ThrowAsync<HttpRequestException>()
            .Where(ex => ex.StatusCode == System.Net.HttpStatusCode.Forbidden);
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task LiveRequest_ExcessiveRetryAfterDoesNotRetryEarly()
    {
        var attempts = 0;
        var handler = new CapturingHttpMessageHandler(_ =>
        {
            Interlocked.Increment(ref attempts);
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(2));
            return response;
        });
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object);
        client.UpdateUserAgent();
        var connection = new ConnectionInfo("http://retry-after.test", "u", "p")
        {
            RequestPolicy = new XtreamRequestPolicy(0, 3, 0, TimeSpan.FromSeconds(5)),
        };

        await FluentActions.Awaiting(() => client.GetLiveCategoryAsync(connection, CancellationToken.None))
            .Should().ThrowAsync<HttpRequestException>()
            .Where(ex => ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests);
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task RetryAfter_ExcessiveDelayBlocksSameHostButNotAnotherHost()
    {
        var host = $"retry-after-{Guid.NewGuid():N}.test";
        var attempts = 0;
        var handler = new CapturingHttpMessageHandler(request =>
        {
            if (request.RequestUri!.Host == host)
            {
                Interlocked.Increment(ref attempts);
                var response = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
                response.Headers.TryAddWithoutValidation("Retry-After", "120");
                return response;
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(OneCategoryJson) };
        });
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object);
        client.UpdateUserAgent();
        var connection = new ConnectionInfo($"http://{host}", "u", "p")
        {
            RequestPolicy = new XtreamRequestPolicy(0, 3, 0, TimeSpan.FromSeconds(5)),
        };
        await FluentActions.Awaiting(() => client.GetLiveCategoryAsync(connection, CancellationToken.None))
            .Should().ThrowAsync<HttpRequestException>();
        attempts.Should().Be(1);

        var paused = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        RequestGate.SleepOverride.Value = (wait, ct) =>
        {
            paused.TrySetResult(wait);
            return Task.Delay(Timeout.Infinite, ct);
        };
        try
        {
            var waiting = client.GetLiveCategoryAsync(connection, cancellation.Token);
            (await paused.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeGreaterThan(TimeSpan.FromSeconds(110));
            var other = new ConnectionInfo($"http://other-{Guid.NewGuid():N}.test", "u", "p");
            (await client.GetLiveCategoryAsync(other, CancellationToken.None)).Should().ContainSingle();
            attempts.Should().Be(1);
            cancellation.Cancel();
            await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            RequestGate.SleepOverride.Value = null;
        }
    }

    [Fact]
    public async Task RetryAfter_NormalDelayPausesBeforeRetryingOnce()
    {
        var attempts = 0;
        var handler = new CapturingHttpMessageHandler(_ =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                var response = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
                response.Headers.TryAddWithoutValidation("Retry-After", "1");
                return response;
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(OneCategoryJson) };
        });
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object);
        client.UpdateUserAgent();
        var connection = new ConnectionInfo($"http://normal-{Guid.NewGuid():N}.test", "u", "p")
        {
            RequestPolicy = new XtreamRequestPolicy(0, 1, 0, TimeSpan.FromSeconds(5)),
        };
        var paused = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RequestGate.SleepOverride.Value = async (wait, ct) =>
        {
            paused.TrySetResult(wait);
            await release.Task.WaitAsync(ct);
            await Task.Delay(wait, ct);
        };
        try
        {
            var request = client.GetLiveCategoryAsync(connection, CancellationToken.None);
            (await paused.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeGreaterThan(TimeSpan.FromMilliseconds(800));
            attempts.Should().Be(1);
            release.TrySetResult();
            (await request.WaitAsync(TimeSpan.FromSeconds(5))).Should().ContainSingle();
            attempts.Should().Be(2);
        }
        finally
        {
            release.TrySetResult();
            RequestGate.SleepOverride.Value = null;
        }
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("-1")]
    [InlineData("999999999999999999999999")]
    [InlineData("Wed, 01 Jan 2020 00:00:00 GMT")]
    public async Task RetryAfter_InvalidOrExpiredValueUsesTerminalFallback(string header)
    {
        var wait = await GetTerminalPauseAsync(header, 3000);
        wait.Should().BeGreaterThan(TimeSpan.FromSeconds(2)).And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task RetryAfter_HttpDateIsHonoredAndBounded()
    {
        var date = DateTimeOffset.UtcNow.AddSeconds(120).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        var wait = await GetTerminalPauseAsync(date, 0);
        wait.Should().BeGreaterThan(TimeSpan.FromSeconds(110)).And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(120));

        var distant = DateTimeOffset.UtcNow.AddYears(10).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        var bounded = await GetTerminalPauseAsync(distant, 0);
        bounded.Should().BeGreaterThan(TimeSpan.FromMinutes(59)).And.BeLessThanOrEqualTo(TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task RetryAfter_TerminalValidDelayAndHugeDeltaAreBounded()
    {
        var terminal = await GetTerminalPauseAsync("2", 0);
        terminal.Should().BeGreaterThan(TimeSpan.FromSeconds(1)).And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(2));

        var huge = await GetTerminalPauseAsync("2147483647", 0);
        huge.Should().BeGreaterThan(TimeSpan.FromMinutes(59)).And.BeLessThanOrEqualTo(TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task RetryAfter_TerminalResponseBlocksConcurrentWaitersUntilCancelled()
    {
        var attempts = 0;
        var handler = new CapturingHttpMessageHandler(_ =>
        {
            Interlocked.Increment(ref attempts);
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
            response.Headers.TryAddWithoutValidation("Retry-After", "120");
            return response;
        });
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object);
        client.UpdateUserAgent();
        var connection = new ConnectionInfo($"http://concurrent-{Guid.NewGuid():N}.test", "u", "p")
        {
            RequestPolicy = new XtreamRequestPolicy(0, 0, 0, TimeSpan.FromSeconds(5), Guid.NewGuid().ToString("N"), 4),
        };
        await FluentActions.Awaiting(() => client.GetLiveCategoryAsync(connection, CancellationToken.None))
            .Should().ThrowAsync<HttpRequestException>();

        var fourPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sleepers = 0;
        using var cancellation = new CancellationTokenSource();
        RequestGate.SleepOverride.Value = (_, ct) =>
        {
            if (Interlocked.Increment(ref sleepers) == 4)
            {
                fourPaused.TrySetResult();
            }

            return Task.Delay(Timeout.Infinite, ct);
        };
        try
        {
            var waiting = Enumerable.Range(0, 404)
                .Select(_ => client.GetLiveCategoryAsync(connection, cancellation.Token))
                .ToArray();
            await fourPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await FluentActions.Awaiting(() => client.GetLiveCategoryAsync(connection, cancellation.Token))
                .Should().ThrowAsync<HttpRequestException>()
                .WithMessage("*queue is full*");
            attempts.Should().Be(1);
            cancellation.Cancel();
            foreach (var request in waiting)
            {
                await FluentActions.Awaiting(() => request).Should().ThrowAsync<OperationCanceledException>();
            }

            attempts.Should().Be(1);
        }
        finally
        {
            RequestGate.SleepOverride.Value = null;
        }
    }

    private async Task<TimeSpan> GetTerminalPauseAsync(string header, int fallbackMs)
    {
        var handler = new CapturingHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
            response.Headers.TryAddWithoutValidation("Retry-After", header);
            return response;
        });
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object);
        client.UpdateUserAgent();
        var connection = new ConnectionInfo($"http://terminal-{Guid.NewGuid():N}.test", "u", "p")
        {
            RequestPolicy = new XtreamRequestPolicy(0, 0, fallbackMs, TimeSpan.FromSeconds(5)),
        };
        await FluentActions.Awaiting(() => client.GetLiveCategoryAsync(connection, CancellationToken.None))
            .Should().ThrowAsync<HttpRequestException>();
        var paused = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        RequestGate.SleepOverride.Value = (wait, ct) =>
        {
            paused.TrySetResult(wait);
            return Task.Delay(Timeout.Infinite, ct);
        };
        try
        {
            var waiting = client.GetLiveCategoryAsync(connection, cancellation.Token);
            var wait = await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();
            return wait;
        }
        finally
        {
            RequestGate.SleepOverride.Value = null;
        }
    }

    [Fact]
    public async Task ProviderConcurrencyLimit_IsolatedAndRespectsChangedPolicy()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var handler = new DelayingHttpMessageHandler(
            _ => TimeSpan.FromMilliseconds(500),
            () =>
            {
                var count = Interlocked.Increment(ref attempts);
                if (count == 1)
                {
                    firstStarted.TrySetResult();
                }
                else if (count == 2)
                {
                    otherStarted.TrySetResult();
                }
            },
            "[{\"category_id\":\"1\",\"category_name\":\"Test\"}]");
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object);
        client.UpdateUserAgent();
        var identity = Guid.NewGuid().ToString("N");
        var original = new ConnectionInfo("http://concurrency.test", "u", "p")
        {
            RequestPolicy = new XtreamRequestPolicy(0, 0, 0, TimeSpan.FromSeconds(5), identity, 2),
        };
        var reduced = new ConnectionInfo("http://concurrency.test", "u", "p")
        {
            RequestPolicy = new XtreamRequestPolicy(0, 0, 0, TimeSpan.FromSeconds(5), identity, 1),
        };
        var otherProvider = new ConnectionInfo("http://concurrency.test", "other", "p")
        {
            RequestPolicy = new XtreamRequestPolicy(0, 0, 0, TimeSpan.FromSeconds(5), identity + "-other", 1),
        };

        var first = client.GetLiveCategoryAsync(original, CancellationToken.None);
        await firstStarted.Task;
        using var cancellation = new CancellationTokenSource();
        var waiting = client.GetLiveCategoryAsync(reduced, cancellation.Token);
        var other = client.GetLiveCategoryAsync(otherProvider, CancellationToken.None);
        await otherStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();
        await Task.WhenAll(first, other);

        attempts.Should().Be(2, "the reduced limit must include requests already in flight for that provider");
    }

    [Fact]
    public async Task ProviderConcurrencyLimit_QueueWaitUsesProviderTimeout()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelayingHttpMessageHandler(
            _ => TimeSpan.FromMilliseconds(500),
            () => started.TrySetResult(),
            "[{\"category_id\":\"1\",\"category_name\":\"Test\"}]");
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object);
        client.UpdateUserAgent();
        var identity = Guid.NewGuid().ToString("N");
        var firstConnection = new ConnectionInfo("http://queue-timeout.test", "u", "p")
        {
            RequestPolicy = new XtreamRequestPolicy(0, 0, 0, TimeSpan.FromSeconds(5), identity, 1),
        };
        var queuedConnection = new ConnectionInfo("http://queue-timeout.test", "u", "p")
        {
            RequestPolicy = new XtreamRequestPolicy(0, 0, 0, TimeSpan.FromMilliseconds(50), identity, 1),
        };

        var first = client.GetLiveCategoryAsync(firstConnection, CancellationToken.None);
        await started.Task;
        await FluentActions.Awaiting(() => client.GetLiveCategoryAsync(queuedConnection, CancellationToken.None))
            .Should().ThrowAsync<TimeoutException>();
        await first;

        handler.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task ProviderConcurrencyLimit_TimeoutBackoffDoesNotHoldSlot()
    {
        var handler = new TimeoutThenSuccessHandler();
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object);
        client.UpdateUserAgent();
        var identity = Guid.NewGuid().ToString("N");
        var slow = new ConnectionInfo($"http://timeout-slot-{Guid.NewGuid():N}.invalid", "u", "p")
        {
            RequestPolicy = new XtreamRequestPolicy(0, 1, 2000, TimeSpan.FromMilliseconds(100), identity, 1),
        };
        var fast = new ConnectionInfo(slow.BaseUrl, "u", "p")
        {
            RequestPolicy = new XtreamRequestPolicy(0, 0, 0, TimeSpan.FromMilliseconds(500), identity, 1),
        };
        using var cancellation = new CancellationTokenSource();
        var retrying = client.GetLiveCategoryAsync(slow, cancellation.Token);
        try
        {
            await handler.FirstTimedOut.Task.WaitAsync(TimeSpan.FromSeconds(5));
            (await client.GetLiveCategoryAsync(fast, CancellationToken.None)).Should().ContainSingle();
            handler.Attempts.Should().Be(2);
        }
        finally
        {
            cancellation.Cancel();
            await FluentActions.Awaiting(() => retrying).Should().ThrowAsync<OperationCanceledException>();
        }
    }

    [Fact]
    public async Task ProviderConcurrencyLimit_BoundsSimultaneousHttpAttempts()
    {
        var handler = new BlockingHttpMessageHandler();
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object);
        client.UpdateUserAgent();
        var connection = new ConnectionInfo("http://bounded-concurrency.test", "u", "p")
        {
            RequestPolicy = new XtreamRequestPolicy(0, 0, 0, TimeSpan.FromSeconds(5), Guid.NewGuid().ToString("N"), 2),
        };

        var requests = Enumerable.Range(0, 3)
            .Select(_ => client.GetLiveCategoryAsync(connection, CancellationToken.None))
            .ToArray();
        await handler.TwoStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        handler.Attempts.Should().Be(2);
        handler.Release.TrySetResult();
        await Task.WhenAll(requests);

        handler.Attempts.Should().Be(3);
    }

    [Fact]
    public async Task ProviderConcurrencyLimit_DoesNotExceedLowerInFlightPolicy()
    {
        var handler = new BlockingHttpMessageHandler();
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object);
        client.UpdateUserAgent();
        var identity = Guid.NewGuid().ToString("N");
        var low = new ConnectionInfo("http://concurrency-change.test", "u", "p")
        {
            RequestPolicy = new XtreamRequestPolicy(0, 0, 0, TimeSpan.FromSeconds(5), identity, 1),
        };
        var high = new ConnectionInfo("http://concurrency-change.test", "u", "p")
        {
            RequestPolicy = new XtreamRequestPolicy(0, 0, 0, TimeSpan.FromMilliseconds(50), identity, 2),
        };

        var first = client.GetLiveCategoryAsync(low, CancellationToken.None);
        await handler.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await FluentActions.Awaiting(() => client.GetLiveCategoryAsync(high, CancellationToken.None))
            .Should().ThrowAsync<TimeoutException>();
        handler.Attempts.Should().Be(1);
        handler.Release.TrySetResult();
        await first;
    }

    [Fact]
    public async Task ProviderConcurrencyLimit_IsSharedBetweenSyncAndLiveTv()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelayingHttpMessageHandler(
            _ => TimeSpan.FromMilliseconds(500),
            () => started.TrySetResult(),
            OneCategoryJson);
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object) { Timeout = TimeSpan.FromSeconds(5), MaxRetries = 0 };
        client.UpdateUserAgent();
        var provider = new ProviderConfig
        {
            BaseUrl = "http://shared-budget.test",
            Username = Guid.NewGuid().ToString("N"),
            Password = "fake-password",
            SyncParallelism = 1,
        };
        var sync = Plugin.CreateProviderConnection(provider);
        var live = new ConnectionInfo(provider.BaseUrl, provider.Username, provider.Password)
        {
            RequestPolicy = new XtreamRequestPolicy(0, 0, 0, TimeSpan.FromMilliseconds(50), sync.RequestPolicy!.ProviderKey, 1),
        };

        var syncRequest = client.GetVodCategoryAsync(sync, CancellationToken.None);
        await started.Task;
        await FluentActions.Awaiting(() => client.GetLiveCategoryAsync(live, CancellationToken.None))
            .Should().ThrowAsync<TimeoutException>();
        await syncRequest;

        handler.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task SyncBudget_ExcessiveRetryAfterDoesNotRetryEarly()
    {
        var attempts = 0;
        var handler = new CapturingHttpMessageHandler(_ =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                var rateLimited = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
                rateLimited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(2));
                return rateLimited;
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(OneCategoryJson),
            };
        });
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object) { MaxRetries = 1, RetryDelayMs = 0 };
        client.UpdateUserAgent();
        var sync = Plugin.CreateProviderConnection(new ProviderConfig
        {
            BaseUrl = "http://sync-retry.test",
            Username = "fake-user",
            Password = "fake-password",
            SyncParallelism = 1,
            MaxRetries = 1,
            RetryDelayMs = 0,
            RequestDelayMs = 0,
        });

        await FluentActions.Awaiting(() => client.GetVodCategoryAsync(sync, CancellationToken.None))
            .Should().ThrowAsync<HttpRequestException>();
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task EpgMethods_TransportTaskCancellationWithLiveCallerToken_RetainsFailureDegradation()
    {
        var handler = new ThrowingHttpMessageHandler(() => new TaskCanceledException("transport went away"));
        using var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, _mockLogger.Object);
        client.UpdateUserAgent(null);
        var connectionInfo = new ConnectionInfo("http://test.example.com", "user", "secret");

        var xmltv = await client.GetXmltvAsync(connectionInfo, CancellationToken.None);
        var simpleTable = await client.GetSimpleDataTableAsync(connectionInfo, 1, CancellationToken.None);

        xmltv.Should().BeNull();
        simpleTable.Should().BeNull();
        handler.Attempts.Should().Be(2);
    }

    [Fact]
    public void RetryDelayMs_ClampedToAnUpperBound()
    {
        // Unbounded, a large configured delay plus exponential doubling turns an ordinary
        // timeout into a multi-day wait and eventually overflows the int passed to Task.Delay.
        var provider = new ProviderConfig { RetryDelayMs = int.MaxValue };

        provider.Validate();

        provider.RetryDelayMs.Should().Be(60000);
    }

    #endregion

    private sealed class TimeoutThenSuccessHandler : HttpMessageHandler
    {
        public TaskCompletionSource FirstTimedOut { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Attempts;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref Attempts) == 1)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                finally
                {
                    FirstTimedOut.TrySetResult();
                }
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(OneCategoryJson) };
        }
    }

    private sealed class CapturingHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private sealed class BlockingHttpMessageHandler : HttpMessageHandler
    {
        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource TwoStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var count = Interlocked.Increment(ref _attempts);
            if (count == 1)
            {
                FirstStarted.TrySetResult();
            }
            else if (count == 2)
            {
                TwoStarted.TrySetResult();
            }

            await Release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(OneCategoryJson) };
        }
    }

    private sealed class ThrowingHttpMessageHandler(Func<Exception> makeException) : HttpMessageHandler
    {
        private int _attempts;

        public int Attempts => _attempts;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _attempts);
            throw makeException();
        }
    }

    private sealed class SequencedHttpMessageHandler(Func<int, string> bodyForAttempt) : HttpMessageHandler
    {
        private int _attempts;

        public int Attempts => _attempts;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var attempt = Interlocked.Increment(ref _attempts);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(bodyForAttempt(attempt), System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class DelayingHttpMessageHandler(Func<int, TimeSpan> delayForAttempt, Action? onRequest = null, string body = "[]")
        : HttpMessageHandler
    {
        private int _attempts;

        public int Attempts => _attempts;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var attempt = Interlocked.Increment(ref _attempts);
            onRequest?.Invoke();

            var delay = delayForAttempt(attempt);
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }
}
