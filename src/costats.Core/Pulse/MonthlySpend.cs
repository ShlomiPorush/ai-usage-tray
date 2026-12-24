namespace costats.Core.Pulse;

public sealed record MonthlySpend(
    decimal AmountUsd,
    decimal? BudgetUsd,
    DateTimeOffset PeriodStart,
    DateTimeOffset PeriodEnd,
    IReadOnlyList<ApiKeySpend>? ByKey = null)
{
    public UsagePulse ToUsagePulse(string providerId, DateTimeOffset capturedAt)
    {
        long? usedPercent = BudgetUsd is > 0 and { } budget
            ? (long)Math.Round(Math.Clamp(AmountUsd / budget, 0, 1) * 100, MidpointRounding.AwayFromZero)
            : null;
        return new UsagePulse(
            providerId,
            capturedAt,
            SessionUsed: usedPercent,
            SessionLimit: usedPercent is null ? null : 100,
            WeekUsed: null,
            WeekLimit: null,
            SessionWindow: usedPercent is null ? null : new QuotaWindow(PeriodEnd - PeriodStart, PeriodEnd),
            WeekWindow: null)
        {
            Spend = this
        };
    }
}

public sealed record ApiKeySpend(string? KeyName, string? KeyIdSuffix, string? Project, decimal AmountUsd);
