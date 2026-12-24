using System.Net;
using System.Security.Cryptography;
using costats.Application.Abstractions;
using costats.Application.Security;
using costats.Application.Settings;
using costats.Core.Pulse;
using costats.Core.Tests.Diagnostics;
using costats.Infrastructure.Providers;
using Xunit;

namespace costats.Core.Tests.Providers;

public sealed class OpenAiSpendSourceTests
{
    private const string Total = """
        {"object":"page","has_more":true,"next_page":"p2","data":[{"results":[{"amount":{"value":4.905e-05,"currency":"usd"}}]}]}
        """;
    private const string TotalSecondPage = """
        {"object":"page","has_more":false,"next_page":null,"data":[{"results":[{"amount":{"value":12.5,"currency":"usd"}}]},{"results":[]}]}
        """;
    private const string ByKey = """
        {"has_more":false,"data":[
          {"results":[
            {"amount":{"value":2},"api_key_id":"key_small","project_id":"proj_1","project_name":"Site"},
            {"amount":{"value":4},"api_key_id":"key_large","project_id":"proj_2","project_name":"App"}]},
          {"results":[
            {"amount":{"value":1.5},"api_key_id":"key_small","project_id":"proj_1","project_name":"Site"},
            {"amount":{"value":0.25},"api_key_id":null,"project_id":"proj_1","project_name":"Site"},
            {"amount":{"value":0.5},"api_key_id":null,"project_id":"proj_2","project_name":"App"}]}]}
        """;

    private readonly string _key = "sk-admin-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private readonly CapturingLogger _logger = new();
    private readonly List<string> _requests = [];
    private readonly FakeVault _vault = new();
    private readonly MutableClock _clock = new() { UtcNow = new(2026, 12, 31, 23, 59, 0, TimeSpan.Zero) };

    [Fact]
    public async Task Reads_the_month_total_over_every_page_and_sums_the_rows_of_each_key()
    {
        var reading = await Source(Answer, budget: 25).ReadAsync(CancellationToken.None);

        var spend = reading.Usage!.Spend!;
        Assert.Equal(12.50004905m, spend.AmountUsd);
        Assert.Equal(50, reading.Usage.SessionUsed);
        Assert.Equal(
            [("Name of key_large", "arge", "App", 4m), ("Name of key_small", "mall", "Site", 3.5m), (null, null, "App", 0.5m), (null, null, "Site", 0.25m)],
            spend.ByKey!.Select(row => (row.KeyName, row.KeyIdSuffix, row.Project!, row.AmountUsd)));
        Assert.All(
            _requests.Where(request => request.Contains("costs", StringComparison.Ordinal)),
            request => Assert.Contains("start_time=1796083200&end_time=1798761600&limit=31", request, StringComparison.Ordinal));
        Assert.DoesNotContain("owner@example.com", reading.ToString() + string.Join(',', spend.ByKey!), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_next_month_starts_from_its_own_first_day()
    {
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);

        var spend = (await Source(Answer).ReadAsync(CancellationToken.None)).Usage!.Spend!;

        Assert.Equal(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), spend.PeriodStart);
        Assert.Equal(new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero), spend.PeriodEnd);
    }

    [Fact]
    public async Task Key_names_and_unknown_keys_are_asked_for_once()
    {
        var source = Source(request => request.RequestUri!.AbsolutePath.EndsWith("key_small", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : Answer(request));

        await source.ReadAsync(CancellationToken.None);
        var second = await source.ReadAsync(CancellationToken.None);

        Assert.Equal(2, _requests.Count(request => request.Contains("/api_keys/", StringComparison.Ordinal)));
        Assert.Null(second.Usage!.Spend!.ByKey!.Single(row => row.KeyIdSuffix == "mall").KeyName);
    }

    [Fact]
    public async Task One_failed_name_does_not_stop_the_others_and_a_rate_limit_does()
    {
        await Source(request => IsNameRequest(request) ? new HttpResponseMessage(HttpStatusCode.BadGateway) : Answer(request))
            .ReadAsync(CancellationToken.None);
        Assert.Equal(2, _requests.Count(request => request.Contains("/api_keys/", StringComparison.Ordinal)));

        _requests.Clear();
        await Source(request => IsNameRequest(request) ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) : Answer(request))
            .ReadAsync(CancellationToken.None);
        Assert.Single(_requests, request => request.Contains("/api_keys/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_breakdown_still_shows_the_total()
    {
        var reading = await Source(request => IsBreakdownRequest(request)
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
            : Answer(request)).ReadAsync(CancellationToken.None);

        Assert.Equal(12.50004905m, reading.Usage!.Spend!.AmountUsd);
        Assert.Null(reading.Usage.Spend.ByKey);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, OpenAiSpendSource.RejectedKeyText)]
    [InlineData(HttpStatusCode.Forbidden, OpenAiSpendSource.RejectedKeyText)]
    [InlineData(HttpStatusCode.InternalServerError, OpenAiSpendSource.UnavailableText)]
    [InlineData(HttpStatusCode.TooManyRequests, OpenAiSpendSource.UnavailableText)]
    public async Task A_failed_total_says_what_to_do_and_shows_no_amount(HttpStatusCode code, string expected)
    {
        var reading = await Source(_ => new HttpResponseMessage(code)).ReadAsync(CancellationToken.None);

        Assert.Null(reading.Usage);
        Assert.Equal(expected, reading.StatusSummary);
        Assert.Single(_requests);
    }

    [Fact]
    public async Task Without_a_stored_key_nothing_is_sent()
    {
        var reading = await Source(Answer, storeKey: false).ReadAsync(CancellationToken.None);

        Assert.Equal(OpenAiSpendSource.MissingKeyText, reading.StatusSummary);
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task A_key_that_cannot_be_sent_is_rejected_without_a_request()
    {
        using var client = Client(Answer);

        var result = await client.ReadTotalAsync("מפתח", _clock.UtcNow, _clock.UtcNow, CancellationToken.None);

        Assert.Equal(OpenAiRequestStatus.Rejected, result.Status);
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task A_slow_total_is_unavailable_and_a_slow_breakdown_or_name_keeps_the_total()
    {
        var limits = TimeSpan.FromMilliseconds(100);

        var slowTotal = await Source(_ => null, limit: limits).ReadAsync(CancellationToken.None);
        var slowBreakdown = await Source(request => IsBreakdownRequest(request) ? null : Answer(request), limit: limits)
            .ReadAsync(CancellationToken.None);
        var slowNames = await Source(request => IsNameRequest(request) ? null : Answer(request), limit: limits)
            .ReadAsync(CancellationToken.None);

        Assert.Equal(OpenAiSpendSource.UnavailableText, slowTotal.StatusSummary);
        Assert.Null(slowBreakdown.Usage!.Spend!.ByKey);
        Assert.Equal(4, slowNames.Usage!.Spend!.ByKey!.Count);
        Assert.All(slowNames.Usage.Spend.ByKey, row => Assert.Null(row.KeyName));
    }

    [Fact]
    public async Task Cancelling_the_refresh_is_not_reported_as_a_failure()
    {
        using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Source(_ => null).ReadAsync(cancelled.Token));
    }

    [Fact]
    public async Task Nothing_private_reaches_the_log()
    {
        await Source(Answer).ReadAsync(CancellationToken.None);
        await Source(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent($"bad key {_key}") })
            .ReadAsync(CancellationToken.None);
        await Source(_ => throw new HttpRequestException($"failed with Bearer {_key}")).ReadAsync(CancellationToken.None);

        Assert.Contains("HTTP 401", _logger.AllText, StringComparison.Ordinal);
        Assert.Contains("HttpRequestException", _logger.AllText, StringComparison.Ordinal);
        foreach (var secret in new[] { _key, _key[..20], "owner@example.com", "key_large", "proj_1", "Name of", "12.5" })
        {
            Assert.DoesNotContain(secret, _logger.AllText, StringComparison.Ordinal);
        }
    }

    private static bool IsNameRequest(HttpRequestMessage request) =>
        request.RequestUri!.AbsolutePath.Contains("/api_keys/", StringComparison.Ordinal);

    private static bool IsBreakdownRequest(HttpRequestMessage request) =>
        request.RequestUri!.Query.Contains("group_by", StringComparison.Ordinal);

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(("Bearer", _key), (request.Headers.Authorization!.Scheme, request.Headers.Authorization.Parameter));
        var body = IsNameRequest(request)
            ? """{"name":"Name of KEY","owner":{"user":{"email":"owner@example.com"}}}""".Replace("KEY", request.RequestUri!.Segments[^1])
            : IsBreakdownRequest(request) ? ByKey
            : request.RequestUri!.Query.Contains("page=p2", StringComparison.Ordinal) ? TotalSecondPage
            : Total;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
    }

    private OpenAiOrganizationClient Client(Func<HttpRequestMessage, HttpResponseMessage?> respond) =>
        new(new Handler(request =>
        {
            _requests.Add(request.RequestUri!.PathAndQuery);
            return respond(request);
        }), _logger);

    private OpenAiSpendSource Source(
        Func<HttpRequestMessage, HttpResponseMessage?> respond,
        decimal? budget = null,
        bool storeKey = true,
        TimeSpan? limit = null)
    {
        var organization = new ApiOrganizationSettings
        {
            Id = "one",
            Type = ApiOrganizationSettings.OpenAiType,
            DisplayName = "Work",
            MonthlyBudgetUsd = budget
        };
        if (storeKey)
        {
            _vault.Secrets[organization.CredentialKey] = _key;
        }

        return new OpenAiSpendSource(organization, _vault, Client(respond), _clock)
        {
            CostsTimeLimit = limit ?? TimeSpan.FromSeconds(20),
            NamesTimeLimit = limit ?? TimeSpan.FromSeconds(5)
        };
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage?> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (respond(request) is { } response)
            {
                return response;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    private sealed class MutableClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; }
    }

    private sealed class FakeVault : ICredentialVault
    {
        public Dictionary<string, string> Secrets { get; } = [];

        public Task SaveAsync(string key, string secret, CancellationToken cancellationToken)
        {
            Secrets[key] = secret;
            return Task.CompletedTask;
        }

        public Task<string?> LoadAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult(Secrets.GetValueOrDefault(key));

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            Secrets.Remove(key);
            return Task.CompletedTask;
        }
    }
}
