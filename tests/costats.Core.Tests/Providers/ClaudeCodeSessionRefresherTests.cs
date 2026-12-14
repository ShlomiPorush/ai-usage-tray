using System.Text.Json;
using costats.Infrastructure.Providers;
using Xunit;

namespace costats.Core.Tests.Providers;

public sealed class ClaudeCodeSessionRefresherTests
{
    private static string Response(string requestId, string subtype) =>
        JsonSerializer.Serialize(new
        {
            type = "control_response",
            response = new { subtype, request_id = requestId, response = new { } }
        });

    private static async Task<(ClaudeSessionRefreshOutcome Outcome, string[] Sent)> ExchangeAsync(params string[] outputLines)
    {
        var input = new StringWriter();
        var output = new StringReader(string.Join("\n", outputLines));
        var outcome = await ClaudeCodeSessionRefresher.ExchangeAsync(input, output, CancellationToken.None);
        var sent = input.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return (outcome, sent);
    }

    [Fact]
    public async Task Answers_to_initialize_and_usage_renew_the_session()
    {
        var (outcome, _) = await ExchangeAsync(
            Response(ClaudeCodeSessionRefresher.InitializeRequestId, "success"),
            Response(ClaudeCodeSessionRefresher.UsageRequestId, "success"));

        Assert.Equal(ClaudeSessionRefreshOutcome.Renewed, outcome);
    }

    [Fact]
    public async Task Only_control_requests_are_sent_so_nothing_reaches_the_model()
    {
        var (_, sent) = await ExchangeAsync(
            Response(ClaudeCodeSessionRefresher.InitializeRequestId, "success"),
            Response(ClaudeCodeSessionRefresher.UsageRequestId, "success"));

        Assert.Equal(2, sent.Length);
        var subtypes = sent.Select(line =>
        {
            using var document = JsonDocument.Parse(line);
            Assert.Equal("control_request", document.RootElement.GetProperty("type").GetString());
            return document.RootElement.GetProperty("request").GetProperty("subtype").GetString();
        });
        Assert.Equal(["initialize", "get_usage"], subtypes);
    }

    [Fact]
    public async Task Unrelated_and_malformed_lines_are_skipped()
    {
        var (outcome, _) = await ExchangeAsync(
            "not json",
            """{"type":"system","subtype":"init"}""",
            Response("someone-else", "error"),
            Response(ClaudeCodeSessionRefresher.InitializeRequestId, "success"),
            Response(ClaudeCodeSessionRefresher.UsageRequestId, "success"));

        Assert.Equal(ClaudeSessionRefreshOutcome.Renewed, outcome);
    }

    [Fact]
    public async Task A_refused_usage_request_is_not_a_renewal()
    {
        var (outcome, _) = await ExchangeAsync(
            Response(ClaudeCodeSessionRefresher.InitializeRequestId, "success"),
            Response(ClaudeCodeSessionRefresher.UsageRequestId, "error"));

        Assert.Equal(ClaudeSessionRefreshOutcome.Refused, outcome);
    }

    [Fact]
    public async Task A_refused_initialize_stops_before_asking_for_usage()
    {
        var (outcome, sent) = await ExchangeAsync(Response(ClaudeCodeSessionRefresher.InitializeRequestId, "error"));

        Assert.Equal(ClaudeSessionRefreshOutcome.Refused, outcome);
        Assert.Single(sent);
    }

    [Fact]
    public async Task A_cli_that_stops_without_answering_reports_no_answer()
    {
        var (outcome, _) = await ExchangeAsync("/status isn't available in this launch.");

        Assert.Equal(ClaudeSessionRefreshOutcome.NoAnswer, outcome);
    }

    [Fact]
    public void The_cli_runs_without_hooks_tools_mcp_servers_or_a_saved_session()
    {
        var arguments = ClaudeCodeSessionRefresher.Arguments;

        Assert.Contains("--safe-mode", arguments);
        Assert.Contains("--strict-mcp-config", arguments);
        Assert.Contains("--no-session-persistence", arguments);
        Assert.Contains("--disable-slash-commands", arguments);
        Assert.Equal("", arguments[arguments.ToList().IndexOf("--tools") + 1]);
    }
}
