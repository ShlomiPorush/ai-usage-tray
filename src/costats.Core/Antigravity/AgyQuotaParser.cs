using System.Globalization;
using System.Text.Json;
using costats.Core.Pulse;

namespace costats.Core.Antigravity;

/// <summary>What the output of <c>agy -p /usage --output-format json</c> turned out to be.</summary>
public enum AgyPayloadKind
{
    /// <summary>No quota: not a JSON object, an unsuccessful command, or no buckets.</summary>
    NoQuota,

    /// <summary>The output has buckets, but no Gemini bucket this parser understands.</summary>
    Unsupported,

    /// <summary>At least one Gemini bucket was read.</summary>
    Accepted
}

/// <summary>One accepted quota bucket, already converted to a used percentage.</summary>
public sealed record AgyQuotaBucket(string Family, string Window, long UsedPercent, DateTimeOffset? ResetsAt);

/// <summary>
/// The quota read from accepted output. Gemini buckets are the account's main
/// windows; the shared "Claude &amp; GPT" buckets are scoped rows only, so the
/// headline colour reflects Gemini alone.
/// </summary>
public sealed record AgyQuotaReading(
    AgyQuotaBucket? GeminiWeekly,
    AgyQuotaBucket? GeminiFiveHour,
    IReadOnlyList<ScopedQuota> OtherQuotas)
{
    /// <summary>Builds the pulse shown by the tray. Never marks the account blocked.</summary>
    public UsagePulse ToUsagePulse(string providerId, DateTimeOffset capturedAt) =>
        new(
            ProviderId: providerId,
            CapturedAt: capturedAt,
            SessionUsed: GeminiFiveHour?.UsedPercent,
            SessionLimit: GeminiFiveHour is null ? null : 100,
            WeekUsed: GeminiWeekly?.UsedPercent,
            WeekLimit: GeminiWeekly is null ? null : 100,
            SessionWindow: GeminiFiveHour is null ? null : new QuotaWindow(AgyQuotaParser.FiveHourWindow, GeminiFiveHour.ResetsAt),
            WeekWindow: GeminiWeekly is null ? null : new QuotaWindow(AgyQuotaParser.WeeklyWindow, GeminiWeekly.ResetsAt))
        {
            ScopedQuotas = OtherQuotas
        };
}

public sealed record AgyParseResult(AgyPayloadKind Kind, AgyQuotaReading? Reading)
{
    public static AgyParseResult NoQuota { get; } = new(AgyPayloadKind.NoQuota, null);
    public static AgyParseResult Unsupported { get; } = new(AgyPayloadKind.Unsupported, null);
}

/// <summary>
/// Reads the JSON that <c>agy -p /usage --output-format json</c> prints: the
/// buckets under <c>command.data.groups[].buckets[]</c>. Only bucket ids of the
/// form <c>&lt;family&gt;-&lt;window&gt;</c> with a known family (<c>gemini</c>,
/// <c>3p</c>) and window (<c>weekly</c>, <c>5h</c>) are used, and only with a
/// finite <c>remaining_fraction</c> in [0, 1]. Anything else is ignored rather
/// than guessed at; an unknown window is never shown as a session.
/// </summary>
public static class AgyQuotaParser
{
    public const string GeminiFamily = "gemini";
    public const string ThirdPartyFamily = "3p";
    public const string WeeklyWindowId = "weekly";
    public const string FiveHourWindowId = "5h";

    public const string GeminiLabel = "Gemini";
    public const string ThirdPartyLabel = "Claude & GPT";

    /// <summary>Group of a weekly scoped row; consumers treat any group containing "week" as weekly.</summary>
    public const string WeeklyGroup = "Weekly";

    /// <summary>Group of a five-hour scoped row.</summary>
    public const string SessionGroup = "Session";

    public const string SuccessStatus = "SUCCESS";

    public static readonly TimeSpan WeeklyWindow = TimeSpan.FromDays(7);
    public static readonly TimeSpan FiveHourWindow = TimeSpan.FromHours(5);

    /// <summary>
    /// How close a full bucket's reset must be to a whole window from the time
    /// of the check for the bucket to count as untouched. Such a bucket's
    /// <c>reset_time</c> is just "now plus the window" and moves on every
    /// check, so it is not shown.
    /// </summary>
    public static readonly TimeSpan UntouchedTolerance = TimeSpan.FromSeconds(120);

    public static AgyParseResult Parse(string? json, DateTimeOffset checkedAt)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return AgyParseResult.NoQuota;
        }

        try
        {
            using var document = JsonDocument.Parse(json.TrimStart('﻿'));
            return Parse(document.RootElement, checkedAt);
        }
        catch (JsonException)
        {
            return AgyParseResult.NoQuota;
        }
    }

    private static AgyParseResult Parse(JsonElement root, DateTimeOffset checkedAt)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            (root.TryGetProperty("status", out var status) &&
             !(status.ValueKind == JsonValueKind.String && status.GetString() == SuccessStatus)))
        {
            return AgyParseResult.NoQuota;
        }

        AgyQuotaBucket? geminiWeekly = null;
        AgyQuotaBucket? geminiFiveHour = null;
        AgyQuotaBucket? otherFiveHour = null;
        AgyQuotaBucket? otherWeekly = null;
        var bucketCount = 0;

        foreach (var value in Buckets(root))
        {
            bucketCount++;
            if (!TryReadBucket(value, checkedAt, out var bucket))
            {
                continue;
            }

            switch (bucket.Family, bucket.Window)
            {
                case (GeminiFamily, WeeklyWindowId):
                    geminiWeekly ??= bucket;
                    break;
                case (GeminiFamily, FiveHourWindowId):
                    geminiFiveHour ??= bucket;
                    break;
                case (ThirdPartyFamily, FiveHourWindowId):
                    otherFiveHour ??= bucket;
                    break;
                case (ThirdPartyFamily, WeeklyWindowId):
                    otherWeekly ??= bucket;
                    break;
            }
        }

        if (bucketCount == 0)
        {
            return AgyParseResult.NoQuota;
        }

        if (geminiWeekly is null && geminiFiveHour is null)
        {
            return AgyParseResult.Unsupported;
        }

        var scoped = new List<ScopedQuota>();
        if (otherFiveHour is not null)
        {
            scoped.Add(ToScoped(otherFiveHour));
        }

        if (otherWeekly is not null)
        {
            scoped.Add(ToScoped(otherWeekly));
        }

        return new AgyParseResult(AgyPayloadKind.Accepted, new AgyQuotaReading(geminiWeekly, geminiFiveHour, scoped));
    }

    /// <summary>Label of a bucket: the family name, plus "5-hour" for the five-hour window.</summary>
    public static string LabelFor(string family, string window)
    {
        var name = family == GeminiFamily ? GeminiLabel : ThirdPartyLabel;
        return window == FiveHourWindowId ? name + " 5-hour" : name;
    }

    private static IEnumerable<JsonElement> Buckets(JsonElement root)
    {
        if (!root.TryGetProperty("command", out var command) || command.ValueKind != JsonValueKind.Object ||
            !command.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var group in groups.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Object ||
                !group.TryGetProperty("buckets", out var buckets) ||
                buckets.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var bucket in buckets.EnumerateArray())
            {
                yield return bucket;
            }
        }
    }

    private static ScopedQuota ToScoped(AgyQuotaBucket bucket) =>
        new(
            LabelFor(bucket.Family, bucket.Window),
            bucket.Window == WeeklyWindowId ? WeeklyGroup : SessionGroup,
            bucket.UsedPercent,
            bucket.ResetsAt,
            IsActive: false);

    private static bool TryReadBucket(JsonElement value, DateTimeOffset checkedAt, out AgyQuotaBucket bucket)
    {
        bucket = null!;
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("id", out var idElement) ||
            idElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var id = idElement.GetString()!;
        var separator = id.IndexOf('-');
        if (separator <= 0 || separator == id.Length - 1)
        {
            return false;
        }

        var family = id[..separator];
        var window = id[(separator + 1)..];
        if (family is not (GeminiFamily or ThirdPartyFamily) || window is not (WeeklyWindowId or FiveHourWindowId))
        {
            return false;
        }

        if (value.TryGetProperty("disabled", out var disabled) && disabled.ValueKind == JsonValueKind.True)
        {
            return false;
        }

        if (!value.TryGetProperty("remaining_fraction", out var fractionElement) ||
            fractionElement.ValueKind != JsonValueKind.Number ||
            !fractionElement.TryGetDouble(out var fraction) ||
            !double.IsFinite(fraction) ||
            fraction < 0 ||
            fraction > 1)
        {
            return false;
        }

        if (!value.TryGetProperty("reset_time", out var resetElement) ||
            resetElement.ValueKind != JsonValueKind.String ||
            !DateTimeOffset.TryParse(
                resetElement.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var resetTime))
        {
            return false;
        }

        var windowLength = window == WeeklyWindowId ? WeeklyWindow : FiveHourWindow;
        var untouched = fraction == 1 && (resetTime - checkedAt - windowLength).Duration() <= UntouchedTolerance;
        var used = (long)Math.Round((1 - fraction) * 100, MidpointRounding.AwayFromZero);

        bucket = new AgyQuotaBucket(family, window, Math.Clamp(used, 0, 100), untouched ? null : resetTime);
        return true;
    }
}
