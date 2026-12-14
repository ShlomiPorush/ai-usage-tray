using System.Diagnostics;
using System.Text.Json;
using costats.Core.Shell;
using Microsoft.Extensions.Logging;

namespace costats.Infrastructure.Providers;

internal enum ClaudeSessionRefreshOutcome
{
    Renewed,
    Refused,
    NoAnswer,
    TimedOut
}

internal static class ClaudeCodeSessionRefresher
{
    internal const string InitializeRequestId = "costats-initialize";
    internal const string UsageRequestId = "costats-usage";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    internal static readonly IReadOnlyList<string> Arguments =
    [
        "--print",
        "--input-format", "stream-json",
        "--output-format", "stream-json",
        "--verbose",
        "--safe-mode",
        "--no-session-persistence",
        "--strict-mcp-config",
        "--disable-slash-commands",
        "--tools", ""
    ];

    internal static async Task<ClaudeSessionRefreshOutcome> RunAsync(
        string claudePath,
        string? configDir,
        string accountLabel,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = CreateStartInfo(claudePath, configDir) };
        var stopwatch = Stopwatch.StartNew();
        process.Start();
        logger.LogDebug("Claude account {Account}: started Claude Code (PID {Pid}) to renew the session", accountLabel, process.Id);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        var stderrDrain = DrainAsync(process.StandardError, timeout.Token);

        try
        {
            var outcome = await ExchangeAsync(process.StandardInput, process.StandardOutput, timeout.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            await DrainAsync(process.StandardOutput, timeout.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await stderrDrain.ConfigureAwait(false);
            logger.LogDebug(
                "Claude account {Account}: Claude Code answered {Outcome} and exited with code {ExitCode} in {ElapsedMs} ms",
                accountLabel,
                outcome,
                process.ExitCode,
                stopwatch.ElapsedMilliseconds);
            return outcome;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Stop(process);
            return ClaudeSessionRefreshOutcome.TimedOut;
        }
        catch
        {
            Stop(process);
            throw;
        }
    }

    internal static async Task<ClaudeSessionRefreshOutcome> ExchangeAsync(
        TextWriter input,
        TextReader output,
        CancellationToken cancellationToken)
    {
        await SendAsync(input, InitializeRequestId, """{"subtype":"initialize"}""", cancellationToken).ConfigureAwait(false);
        var initialize = await ReadResponseAsync(output, InitializeRequestId, cancellationToken).ConfigureAwait(false);
        if (initialize != ClaudeSessionRefreshOutcome.Renewed)
        {
            return initialize;
        }

        await SendAsync(input, UsageRequestId, """{"subtype":"get_usage","skip_behaviors":true}""", cancellationToken).ConfigureAwait(false);
        return await ReadResponseAsync(output, UsageRequestId, cancellationToken).ConfigureAwait(false);
    }

    private static async Task SendAsync(TextWriter input, string requestId, string request, CancellationToken cancellationToken)
    {
        var line = $$"""{"type":"control_request","request_id":"{{requestId}}","request":{{request}}}""";
        await input.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
        await input.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ClaudeSessionRefreshOutcome> ReadResponseAsync(
        TextReader output,
        string requestId,
        CancellationToken cancellationToken)
    {
        while (await output.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (ReadResponseSubtype(line, requestId) is { } subtype)
            {
                return subtype == "success" ? ClaudeSessionRefreshOutcome.Renewed : ClaudeSessionRefreshOutcome.Refused;
            }
        }

        return ClaudeSessionRefreshOutcome.NoAnswer;
    }

    private static string? ReadResponseSubtype(string line, string requestId)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                type.GetString() != "control_response" ||
                !root.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object ||
                !response.TryGetProperty("request_id", out var id) || id.ValueKind != JsonValueKind.String ||
                id.GetString() != requestId)
            {
                return null;
            }

            return response.TryGetProperty("subtype", out var subtype) && subtype.ValueKind == JsonValueKind.String
                ? subtype.GetString()
                : string.Empty;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ProcessStartInfo CreateStartInfo(string claudePath, string? configDir)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = claudePath,
            WorkingDirectory = SystemExecutables.TrustedWorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (configDir is not null)
        {
            startInfo.Environment["CLAUDE_CONFIG_DIR"] = configDir;
        }

        return startInfo;
    }

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(1000);
            }
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static async Task DrainAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        try
        {
            await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
        }
    }
}
