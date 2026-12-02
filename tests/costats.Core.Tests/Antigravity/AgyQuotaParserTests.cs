using costats.Core.Antigravity;
using Xunit;

namespace costats.Core.Tests.Antigravity;

public sealed class AgyQuotaParserTests
{
    private static readonly DateTimeOffset CheckedAt = AgyFixtures.CheckedAt;

    private static string Output(params string[] buckets) =>
        "{\"status\":\"SUCCESS\",\"command\":{\"name\":\"usage\",\"data\":{\"groups\":[{\"name\":\"Models\",\"buckets\":[" +
        string.Join(",", buckets) +
        "]}]}}}";

    private static AgyParseResult Parse(string json) => AgyQuotaParser.Parse(json, CheckedAt);

    [Fact]
    public void Real_output_of_agy_1_4_10_is_an_untouched_gemini_weekly_window()
    {
        var result = AgyQuotaParser.Parse(AgyFixtures.RealUsageOutput, AgyFixtures.RealUsageCheckedAt);

        Assert.Equal(AgyPayloadKind.Accepted, result.Kind);
        var reading = result.Reading!;
        Assert.Equal(0, reading.GeminiWeekly!.UsedPercent);
        Assert.Null(reading.GeminiWeekly.ResetsAt);
        Assert.Null(reading.GeminiFiveHour);
        Assert.Empty(reading.OtherQuotas);
    }

    [Fact]
    public void Real_output_read_well_before_its_reset_keeps_the_reset_time()
    {
        var reading = AgyQuotaParser.Parse(AgyFixtures.RealUsageOutput, AgyFixtures.RealUsageCheckedAt.AddDays(2)).Reading!;

        Assert.Equal(new DateTimeOffset(2026, 12, 9, 22, 34, 9, TimeSpan.Zero), reading.GeminiWeekly!.ResetsAt);
    }

    [Fact]
    public void Gemini_maps_to_the_main_window_and_claude_gpt_to_a_scoped_row_across_groups()
    {
        var result = Parse(AgyFixtures.UsageOutput);

        Assert.Equal(AgyPayloadKind.Accepted, result.Kind);
        var reading = result.Reading!;
        Assert.Null(reading.GeminiFiveHour);
        Assert.Equal(100, reading.GeminiWeekly!.UsedPercent);
        Assert.Equal(new DateTimeOffset(2026, 11, 4, 12, 58, 7, TimeSpan.Zero), reading.GeminiWeekly.ResetsAt);

        var scoped = Assert.Single(reading.OtherQuotas);
        Assert.Equal("Claude & GPT", scoped.Label);
        Assert.Equal("Weekly", scoped.Group);
        Assert.Equal(0, scoped.UsedPercent);
        Assert.False(scoped.IsActive);
        Assert.Null(scoped.ResetsAt);

        var pulse = reading.ToUsagePulse("antigravity", CheckedAt);
        Assert.Equal(100, pulse.WeekUsed);
        Assert.Equal(100, pulse.WeekLimit);
        Assert.Equal(TimeSpan.FromDays(7), pulse.WeekWindow!.Duration);
        Assert.Null(pulse.SessionUsed);
        Assert.Null(pulse.SessionWindow);
        Assert.False(pulse.IsBlocked);
        Assert.Single(pulse.ScopedQuotas);
    }

    [Fact]
    public void An_email_in_the_output_is_never_carried_into_the_reading()
    {
        Assert.Contains(AgyFixtures.Email, AgyFixtures.UsageOutputWithPlaceholderEmail, StringComparison.Ordinal);
        var reading = Parse(AgyFixtures.UsageOutputWithPlaceholderEmail).Reading!;

        Assert.DoesNotContain(AgyFixtures.Email, reading.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(AgyFixtures.Email, reading.ToUsagePulse("antigravity", CheckedAt).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Five_hour_buckets_become_the_session_window_and_a_labelled_scoped_row()
    {
        var json = Output(
            """{"id":"gemini-5h","remaining_fraction":0.375,"reset_time":"2026-10-30T12:00:00Z"}""",
            """{"id":"gemini-weekly","remaining_fraction":0.8,"reset_time":"2026-11-04T12:00:00Z"}""",
            """{"id":"3p-5h","remaining_fraction":0.25,"reset_time":"2026-10-30T11:00:00Z"}""",
            """{"id":"3p-weekly","remaining_fraction":0.9,"reset_time":"2026-11-05T12:00:00Z"}""");

        var pulse = Parse(json).Reading!.ToUsagePulse("antigravity", CheckedAt);

        Assert.Equal(63, pulse.SessionUsed);
        Assert.Equal(100, pulse.SessionLimit);
        Assert.Equal(TimeSpan.FromHours(5), pulse.SessionWindow!.Duration);
        Assert.Equal(new DateTimeOffset(2026, 10, 30, 12, 0, 0, TimeSpan.Zero), pulse.SessionWindow.ResetsAt);
        Assert.Equal(20, pulse.WeekUsed);

        Assert.Collection(
            pulse.ScopedQuotas,
            session =>
            {
                Assert.Equal("Claude & GPT 5-hour", session.Label);
                Assert.Equal("Session", session.Group);
                Assert.Equal(75, session.UsedPercent);
                Assert.NotNull(session.ResetsAt);
            },
            weekly =>
            {
                Assert.Equal("Claude & GPT", weekly.Label);
                Assert.Equal("Weekly", weekly.Group);
                Assert.Equal(10, weekly.UsedPercent);
            });
    }

    [Fact]
    public void A_disabled_bucket_is_skipped()
    {
        var json = Output(
            """{"id":"gemini-5h","remaining_fraction":0.5,"reset_time":"2026-10-30T12:00:00Z","disabled":true}""",
            """{"id":"gemini-weekly","remaining_fraction":0.5,"reset_time":"2026-11-04T12:00:00Z"}""");

        var pulse = Parse(json).Reading!.ToUsagePulse("antigravity", CheckedAt);

        Assert.Null(pulse.SessionUsed);
        Assert.Equal(50, pulse.WeekUsed);
    }

    [Fact]
    public void A_bucket_with_only_remaining_amount_is_ignored()
    {
        var json = Output("""{"id":"gemini-weekly","remaining_amount":120,"reset_time":"2026-11-04T12:00:00Z"}""");

        Assert.Equal(AgyPayloadKind.Unsupported, Parse(json).Kind);
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("-0.1")]
    [InlineData("\"0.5\"")]
    [InlineData("null")]
    public void A_fraction_outside_zero_to_one_or_not_a_number_is_ignored(string fraction)
    {
        var json = Output("{\"id\":\"gemini-weekly\",\"remaining_fraction\":" + fraction + ",\"reset_time\":\"2026-11-04T12:00:00Z\"}");

        Assert.Equal(AgyPayloadKind.Unsupported, Parse(json).Kind);
    }

    [Theory]
    [InlineData("gemini-daily")]
    [InlineData("gemini-pro-weekly")]
    [InlineData("vertex-weekly")]
    [InlineData("gemini")]
    [InlineData("-weekly")]
    [InlineData("gemini-")]
    public void Unknown_families_and_windows_are_ignored_and_never_become_a_session(string bucketId)
    {
        var json = Output("{\"id\":\"" + bucketId + "\",\"remaining_fraction\":0.5,\"reset_time\":\"2026-11-04T12:00:00Z\"}");

        Assert.Equal(AgyPayloadKind.Unsupported, Parse(json).Kind);
    }

    [Fact]
    public void A_bucket_without_an_id_is_ignored()
    {
        var json = Output("""{"window":"weekly","remaining_fraction":0.5,"reset_time":"2026-11-04T12:00:00Z"}""");

        Assert.Equal(AgyPayloadKind.Unsupported, Parse(json).Kind);
    }

    [Fact]
    public void Unknown_buckets_next_to_a_gemini_bucket_are_dropped()
    {
        var json = Output(
            """{"id":"gemini-weekly","remaining_fraction":0.5,"reset_time":"2026-11-04T12:00:00Z"}""",
            """{"id":"gemini-daily","remaining_fraction":0.1,"reset_time":"2026-10-31T12:00:00Z"}""",
            """{"id":"other-5h","remaining_fraction":0.1,"reset_time":"2026-10-30T12:00:00Z"}""");

        var pulse = Parse(json).Reading!.ToUsagePulse("antigravity", CheckedAt);

        Assert.Null(pulse.SessionUsed);
        Assert.Equal(50, pulse.WeekUsed);
        Assert.Empty(pulse.ScopedQuotas);
    }

    [Fact]
    public void A_bucket_missing_its_reset_time_is_ignored()
    {
        Assert.Equal(AgyPayloadKind.Unsupported, Parse(Output("""{"id":"gemini-weekly","remaining_fraction":0.5}""")).Kind);
    }

    [Fact]
    public void Quota_without_any_gemini_bucket_is_unsupported()
    {
        Assert.Equal(AgyPayloadKind.Unsupported, Parse(AgyFixtures.ThirdPartyOnlyOutput).Kind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("""{"status":"SUCCESS","command":{"name":"usage","data":{"groups":[]}}}""")]
    [InlineData("""{"status":"SUCCESS","command":{"name":"usage","data":{"groups":[{"name":"Gemini Models","buckets":[]}]}}}""")]
    [InlineData("""{"status":"SUCCESS","command":{"name":"usage"}}""")]
    [InlineData("""{"status":"SUCCESS","response":"hello"}""")]
    [InlineData("""{"status":"ERROR","command":{"name":"usage","data":{"groups":[{"buckets":[{"id":"gemini-weekly","remaining_fraction":0.5,"reset_time":"2026-11-04T12:00:00Z"}]}]}}}""")]
    [InlineData("""{"status":null,"command":{"name":"usage","data":{"groups":[{"buckets":[{"id":"gemini-weekly","remaining_fraction":0.5,"reset_time":"2026-11-04T12:00:00Z"}]}]}}}""")]
    public void Output_without_quota_or_from_a_failed_command_is_no_quota(string json)
    {
        Assert.Equal(AgyPayloadKind.NoQuota, Parse(json).Kind);
    }

    [Fact]
    public void A_full_bucket_with_a_reset_well_inside_the_window_keeps_its_reset_time()
    {
        var bucket = Parse(Output("""{"id":"gemini-weekly","remaining_fraction":1,"reset_time":"2026-11-04T12:00:00Z"}""")).Reading!.GeminiWeekly!;

        Assert.Equal(0, bucket.UsedPercent);
        Assert.Equal(new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero), bucket.ResetsAt);
    }

    [Theory]
    [InlineData("2026-10-30T13:00:00Z")]
    [InlineData("2026-10-30T12:58:20Z")]
    [InlineData("2026-10-30T13:01:40Z")]
    public void An_untouched_five_hour_bucket_has_no_reset_time(string resetTime)
    {
        var json = Output("{\"id\":\"gemini-5h\",\"remaining_fraction\":1,\"reset_time\":\"" + resetTime + "\"}");

        Assert.Null(Parse(json).Reading!.GeminiFiveHour!.ResetsAt);
    }

    [Fact]
    public void A_partly_used_bucket_keeps_its_reset_time_even_near_the_window_length()
    {
        var json = Output("""{"id":"gemini-5h","remaining_fraction":0.99,"reset_time":"2026-10-30T13:00:00Z"}""");

        Assert.NotNull(Parse(json).Reading!.GeminiFiveHour!.ResetsAt);
    }
}
