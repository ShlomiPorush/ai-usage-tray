using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace costats.Infrastructure.Providers;

public enum OpenAiRequestStatus
{
    Success,
    Rejected,
    NotFound,
    RateLimited,
    Unavailable
}

public sealed record OpenAiResult<T>(OpenAiRequestStatus Status, T? Value = default);

public sealed record OpenAiCostRow(string? KeyId, string? ProjectId, string? ProjectName, decimal AmountUsd);

public sealed class OpenAiOrganizationClient : IDisposable
{
    private const int MaximumNameLength = 100;

    private readonly HttpClient _httpClient;
    private readonly ILogger _logger;

    public OpenAiOrganizationClient(ILogger<OpenAiOrganizationClient>? logger = null) : this(new HttpClient(), logger)
    {
    }

    internal OpenAiOrganizationClient(HttpMessageHandler handler, ILogger? logger = null)
        : this(new HttpClient(handler), logger)
    {
    }

    private OpenAiOrganizationClient(HttpClient httpClient, ILogger? logger)
    {
        _logger = logger ?? NullLogger.Instance;
        _httpClient = httpClient;
        _httpClient.BaseAddress = new Uri("https://api.openai.com/");
        _httpClient.Timeout = TimeSpan.FromSeconds(20);
    }

    public async Task<OpenAiResult<decimal>> ReadTotalAsync(
        string key, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken)
    {
        var rows = await ReadCostsAsync("total", key, start, end, string.Empty, cancellationToken).ConfigureAwait(false);
        return new OpenAiResult<decimal>(rows.Status, rows.Value?.Sum(row => row.AmountUsd) ?? 0);
    }

    public Task<OpenAiResult<IReadOnlyList<OpenAiCostRow>>> ReadByKeyAsync(
        string key, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken) =>
        ReadCostsAsync("by key", key, start, end, "&group_by=api_key_id&group_by=project_id", cancellationToken);

    public Task<OpenAiResult<string>> ReadKeyNameAsync(
        string key, string projectId, string keyId, CancellationToken cancellationToken) =>
        GetAsync(
            "key name",
            key,
            $"v1/organization/projects/{Uri.EscapeDataString(projectId)}/api_keys/{Uri.EscapeDataString(keyId)}",
            root => TextOf(root, "name"),
            cancellationToken);

    private async Task<OpenAiResult<IReadOnlyList<OpenAiCostRow>>> ReadCostsAsync(
        string kind,
        string key,
        DateTimeOffset start,
        DateTimeOffset end,
        string grouping,
        CancellationToken cancellationToken)
    {
        var path = $"v1/organization/costs?start_time={start.ToUnixTimeSeconds()}&end_time={end.ToUnixTimeSeconds()}&limit=31{grouping}";
        var rows = new List<OpenAiCostRow>();
        string? page = null;
        do
        {
            var result = await GetAsync(
                kind,
                key,
                page is null ? path : $"{path}&page={Uri.EscapeDataString(page)}",
                ParseCostPage,
                cancellationToken).ConfigureAwait(false);
            if (result.Status != OpenAiRequestStatus.Success)
            {
                return new OpenAiResult<IReadOnlyList<OpenAiCostRow>>(result.Status);
            }

            rows.AddRange(result.Value!.Rows);
            page = result.Value.NextPage;
        }
        while (page is not null);

        return new OpenAiResult<IReadOnlyList<OpenAiCostRow>>(OpenAiRequestStatus.Success, rows);
    }

    private async Task<OpenAiResult<T>> GetAsync<T>(
        string kind,
        string key,
        string path,
        Func<JsonElement, T?> parse,
        CancellationToken cancellationToken)
    {
        if (!key.All(character => character is > ' ' and < (char)127))
        {
            return new OpenAiResult<T>(OpenAiRequestStatus.Rejected);
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            _logger.LogDebug(
                "OpenAI organization request ({Kind}): HTTP {StatusCode} in {ElapsedMs} ms",
                kind,
                (int)response.StatusCode,
                stopwatch.ElapsedMilliseconds);
            if (!response.IsSuccessStatusCode)
            {
                return new OpenAiResult<T>(StatusOf(response.StatusCode));
            }

            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
            return parse(document.RootElement) is { } value
                ? new OpenAiResult<T>(OpenAiRequestStatus.Success, value)
                : new OpenAiResult<T>(OpenAiRequestStatus.Unavailable);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                "OpenAI organization request ({Kind}) failed after {ElapsedMs} ms: {ErrorKind}",
                kind,
                stopwatch.ElapsedMilliseconds,
                ex.GetType().Name);
            return new OpenAiResult<T>(OpenAiRequestStatus.Unavailable);
        }
    }

    private static OpenAiRequestStatus StatusOf(HttpStatusCode code) => code switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => OpenAiRequestStatus.Rejected,
        HttpStatusCode.NotFound => OpenAiRequestStatus.NotFound,
        HttpStatusCode.TooManyRequests => OpenAiRequestStatus.RateLimited,
        _ => OpenAiRequestStatus.Unavailable
    };

    private sealed record CostPage(IReadOnlyList<OpenAiCostRow> Rows, string? NextPage);

    private static CostPage ParseCostPage(JsonElement root)
    {
        var rows = new List<OpenAiCostRow>();
        foreach (var bucket in root.GetProperty("data").EnumerateArray())
        {
            foreach (var row in bucket.GetProperty("results").EnumerateArray())
            {
                rows.Add(new OpenAiCostRow(
                    TextOf(row, "api_key_id"),
                    TextOf(row, "project_id"),
                    TextOf(row, "project_name"),
                    row.GetProperty("amount").GetProperty("value").GetDecimal()));
            }
        }

        var hasMore = root.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True;
        return new CostPage(rows, hasMore ? root.GetProperty("next_page").GetString() : null);
    }

    private static string? TextOf(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value) ||
            value.ValueKind != JsonValueKind.String ||
            value.GetString()?.Trim() is not { Length: > 0 } text)
        {
            return null;
        }

        return text.Length <= MaximumNameLength ? text : text[..MaximumNameLength];
    }

    public void Dispose() => _httpClient.Dispose();
}
