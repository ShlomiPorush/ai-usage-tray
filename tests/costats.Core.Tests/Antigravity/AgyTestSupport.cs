using costats.Core.Antigravity;
using costats.Infrastructure.Antigravity;

namespace costats.Core.Tests.Antigravity;

/// <summary>Payloads and fakes shared by the Antigravity tests. No real agy is ever started.</summary>
internal static class AgyFixtures
{
    /// <summary>What agy 1.4.10 printed for <c>-p /usage --output-format json</c>, unchanged.</summary>
    public const string RealUsageOutput = """
        {"conversation_id":"","status":"SUCCESS","response":"Gemini Models\tWeekly Limit Remaining\t100%\t2026-12-09T22:34:09Z\n","duration_seconds":0,"num_turns":0,"usage":{"input_tokens":0,"output_tokens":0,"thinking_tokens":0,"cache_read_tokens":0,"total_tokens":0},"command":{"name":"usage","data":{"description":"Within each group, models share a weekly limit. Quota is consumed proportionally to the cost of the tokens. Thus, limits will last longer with shorter tasks or using more cost-effective models. Your weekly limit is tied directly to your individual tier.","groups":[{"name":"Gemini Models","description":"Models within this group: Gemini 4 Hydrogen","buckets":[{"id":"gemini-weekly","name":"Weekly Limit Remaining","window":"weekly","remaining_fraction":1,"reset_time":"2026-12-09T22:34:09Z"}]}]}}}
        """;

    public static readonly DateTimeOffset RealUsageCheckedAt = new(2026, 12, 2, 22, 34, 9, TimeSpan.Zero);

    public static readonly DateTimeOffset CheckedAt = new(2026, 10, 30, 8, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// The shape of <see cref="RealUsageOutput"/> with a used Gemini bucket and
    /// a "Claude &amp; GPT" bucket that is untouched at <see cref="CheckedAt"/>.
    /// </summary>
    public const string UsageOutput = """
        {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[
          {"name":"Gemini Models","buckets":[{"id":"gemini-weekly","window":"weekly","remaining_fraction":0,"reset_time":"2026-11-04T12:58:07Z"}]},
          {"name":"Claude & GPT Models","buckets":[{"id":"3p-weekly","window":"weekly","remaining_fraction":1,"reset_time":"2026-11-06T08:00:00Z"}]}]}}}
        """;

    /// <summary>
    /// <see cref="UsageOutput"/> with a placeholder email, for the tests that
    /// prove an email agy might add never travels further.
    /// </summary>
    public static string UsageOutputWithPlaceholderEmail =>
        UsageOutput.Replace("{\"status\":", "{\"email\":\"" + Email + "\",\"status\":", StringComparison.Ordinal);

    /// <summary>Output with quota but no Gemini bucket.</summary>
    public const string ThirdPartyOnlyOutput = """
        {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[
          {"name":"Claude & GPT Models","buckets":[{"id":"3p-weekly","remaining_fraction":0.5,"reset_time":"2026-11-06T00:10:57Z"}]}]}}}
        """;

    public const string Email = "secret.person@example.com";

    public static string CmdExe => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    public static AgyQuotaReading Reading(string output) => AgyQuotaParser.Parse(output, CheckedAt).Reading!;

    public static string NewBasePath(string name) =>
        Path.Combine(Path.GetTempPath(), "ai-usage-tray-agy-tests", name + "-" + Guid.NewGuid().ToString("N"));

    /// <summary>Best-effort clean-up; retries briefly while ended processes release their working folder.</summary>
    public static void DeleteQuietly(string path)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }

                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }
}

internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public void Advance(TimeSpan by) => Now += by;
}

internal sealed class FakeUptime(long start) : IUptimeClock
{
    public long Value { get; set; } = start;

    public long TickCount64 => Value;

    /// <summary>The boot counter; null simulates a machine where it cannot be read.</summary>
    public long? BootId { get; set; }

    public void Advance(TimeSpan by) => Value += (long)by.TotalMilliseconds;
}
