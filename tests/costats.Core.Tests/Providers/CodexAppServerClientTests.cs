using costats.Infrastructure.Providers;
using Xunit;

namespace costats.Core.Tests.Providers;

public sealed class CodexAppServerClientTests
{
    [Fact]
    public void Account_read_request_never_asks_Codex_to_refresh_the_session()
    {
        Assert.Equal(
            "{\"method\":\"account/read\",\"id\":3,\"params\":{\"refreshToken\":false}}",
            CodexAppServerClient.AccountReadRequest);
    }

    [Theory]
    [InlineData("401 Unauthorized")]
    [InlineData("refresh token expired")]
    [InlineData("authentication required")]
    [InlineData("Please sign in again")]
    public void Authentication_errors_are_recognized_for_alerting(string error)
    {
        Assert.True(CodexAppServerClient.IsAuthenticationError(error));
    }

    [Fact]
    public void Ordinary_app_server_errors_do_not_claim_that_sign_in_expired()
    {
        Assert.False(CodexAppServerClient.IsAuthenticationError("Rate limit payload was unavailable"));
    }

    [Fact]
    public async Task Signed_out_account_requires_sign_in()
    {
        var fake = await FakeCodex.CreateAsync(signedIn: false);
        try
        {
            var result = await fake.FetchAsync();

            Assert.NotNull(result);
            Assert.True(result.RequiresSignIn);
        }
        finally
        {
            fake.Dispose();
        }
    }

    [Fact]
    public async Task Signed_in_account_returns_rate_limits_without_a_session_refresh()
    {
        var fake = await FakeCodex.CreateAsync(signedIn: true);
        try
        {
            var result = await fake.FetchAsync();

            Assert.NotNull(result);
            Assert.False(result.RequiresSignIn);
            Assert.Equal(34, result.SessionRemainingPercent);
            Assert.Equal("person@example.com", result.Email);
            Assert.DoesNotContain("refresh", fake.ReceivedRequests(), StringComparison.Ordinal);
        }
        finally
        {
            fake.Dispose();
        }
    }

    private sealed class FakeCodex : IDisposable
    {
        private readonly DirectoryInfo _directory;

        private FakeCodex(DirectoryInfo directory) => _directory = directory;

        private string Executable => Path.Combine(_directory.FullName, "fake-codex.cmd");
        private string RequestLog => Path.Combine(_directory.FullName, "requests.log");

        public static async Task<FakeCodex> CreateAsync(bool signedIn)
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("This fake is a Windows batch file.");
            }

            var fake = new FakeCodex(Directory.CreateTempSubdirectory("fake-codex-"));
            var script = Path.Combine(fake._directory.FullName, "fake-codex.ps1");
            await File.WriteAllTextAsync(script, """
                $signedIn = $__SIGNED_IN__
                $log = '__REQUEST_LOG__'
                while ($null -ne ($line = [Console]::In.ReadLine())) {
                  if ($line -match '"refreshToken":true') { Add-Content $log 'refresh' }
                  if ($line -notmatch '"id":(\d+)') { continue }
                  $id = $Matches[1]
                  if ($line -match 'account/rateLimits/read') {
                    [Console]::Out.WriteLine('{"id":' + $id + ',"result":{"rateLimits":{"limitId":"codex","primary":{"usedPercent":66,"windowDurationMins":300,"resetsAt":1785674040},"secondary":{"usedPercent":40,"windowDurationMins":10080,"resetsAt":1785945600}}}}')
                  } elseif ($line -match 'account/read') {
                    if ($signedIn) { [Console]::Out.WriteLine('{"id":' + $id + ',"result":{"account":{"type":"chatgpt","email":"person@example.com","planType":"pro"},"requiresOpenaiAuth":false}}') }
                    else { [Console]::Out.WriteLine('{"id":' + $id + ',"result":{"account":null,"requiresOpenaiAuth":true}}') }
                  }
                  [Console]::Out.Flush()
                }
                """
                .Replace("__SIGNED_IN__", signedIn ? "true" : "false", StringComparison.Ordinal)
                .Replace("__REQUEST_LOG__", fake.RequestLog, StringComparison.Ordinal));
            await File.WriteAllTextAsync(fake.Executable,
                $"@powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\"\r\n");
            return fake;
        }

        public async Task<CodexAppServerRateLimitSnapshot?> FetchAsync()
        {
            using var client = new CodexAppServerClient(Executable, TimeSpan.FromSeconds(20));
            return await client.FetchAsync(
                Path.Combine(_directory.FullName, "home"),
                CancellationToken.None);
        }

        public string ReceivedRequests() =>
            File.Exists(RequestLog) ? File.ReadAllText(RequestLog) : string.Empty;

        public void Dispose()
        {
            try
            {
                _directory.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The fake may still be exiting; the temp folder is harmless.
            }
        }
    }

    [Fact]
    public async Task FetchAsync_sends_handshake_and_returns_rate_limits()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var tempDirectory = Directory.CreateTempSubdirectory("fake-codex-");
        var fakeCodex = Path.Combine(tempDirectory.FullName, "codex");
        await File.WriteAllTextAsync(fakeCodex, """
            #!/bin/sh
            read initialize
            read initialized
            read account
            printf '%s\n' '{"id":3,"result":{"account":{"type":"chatgpt","email":"person@example.com","planType":"plus"},"requiresOpenaiAuth":false}}'
            read limits
            printf '%s\n' '{"id":2,"result":{"rateLimits":{"limitId":"codex","primary":{"usedPercent":66,"windowDurationMins":300,"resetsAt":1785674040},"secondary":{"usedPercent":40,"windowDurationMins":10080,"resetsAt":1785945600}}}}'
            """);
        File.SetUnixFileMode(fakeCodex,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        try
        {
            using var client = new CodexAppServerClient(fakeCodex, TimeSpan.FromSeconds(5));

            var result = await client.FetchAsync(tempDirectory.FullName, CancellationToken.None);

            Assert.NotNull(result);
            Assert.Equal(34, result.SessionRemainingPercent);
            Assert.Equal(60, result.WeeklyRemainingPercent);
            Assert.Equal("person@example.com", result.Email);
        }
        finally
        {
            tempDirectory.Delete(recursive: true);
        }
    }
}
