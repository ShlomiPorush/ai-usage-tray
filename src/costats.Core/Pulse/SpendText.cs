using System.Globalization;

namespace costats.Core.Pulse;

public static class SpendText
{
    public const string BreakdownHeading = "Used by API key";
    public const string BreakdownUnavailable = "The breakdown is not available right now.";

    public static string Summary(MonthlySpend spend, bool showRemaining)
    {
        ArgumentNullException.ThrowIfNull(spend);
        if (spend.BudgetUsd is not { } budget)
        {
            return $"{Amount(spend.AmountUsd)} used this month";
        }

        return showRemaining
            ? $"{Amount(Math.Max(0, budget - spend.AmountUsd))} of {Amount(budget)} remaining this month"
            : $"{Amount(spend.AmountUsd)} of {Amount(budget)} used this month";
    }

    public static string Amount(decimal usd) => usd is > 0 and < 0.01m
        ? "<$0.01"
        : "$" + Math.Round(usd, 2, MidpointRounding.AwayFromZero).ToString("N2", CultureInfo.InvariantCulture);

    public static IReadOnlyList<ApiKeySpendLine> Lines(IReadOnlyList<ApiKeySpend> byKey)
    {
        ArgumentNullException.ThrowIfNull(byKey);
        var sharedNames = byKey
            .Where(key => key.KeyName is not null)
            .GroupBy(key => key.KeyName!, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return byKey.Select(key => new ApiKeySpendLine(LabelOf(key, sharedNames), key.Project, key.AmountUsd)).ToList();
    }

    private static string LabelOf(ApiKeySpend key, HashSet<string> sharedNames) => key switch
    {
        { KeyIdSuffix: null } => "Not tied to a key",
        { KeyName: null } => $"Unnamed key ({key.KeyIdSuffix})",
        _ when sharedNames.Contains(key.KeyName) => $"{key.KeyName} ({key.KeyIdSuffix})",
        _ => key.KeyName
    };
}

public sealed record ApiKeySpendLine(string Name, string? Project, decimal AmountUsd);
