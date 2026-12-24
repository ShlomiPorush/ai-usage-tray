using System.Globalization;
using costats.Core.Alerts;
using costats.Core.Pulse;
using costats.Core.Remote;
using costats.Core.Tray;
using Xunit;

namespace costats.Core.Tests.Pulse;

public sealed class MonthlySpendTests
{
    private const string Organization = "openai-api:one";
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0, 0)]
    [InlineData(42.1, 42)]
    [InlineData(89.5, 90)]
    [InlineData(250, 100)]
    public void A_budget_turns_the_spend_into_a_percent_that_ends_with_the_month(double spent, long expectedPercent)
    {
        var pulse = Spend((decimal)spent, 100).ToUsagePulse(Organization, Now);

        Assert.Equal(expectedPercent, pulse.SessionUsed);
        Assert.Equal(100, pulse.SessionLimit);
        Assert.Equal(End, pulse.SessionWindow!.ResetsAt);
        Assert.Equal("Budget", pulse.SessionLabel);
        Assert.False(pulse.IsBlocked);
    }

    [Fact]
    public void Without_a_budget_there_is_no_percent_window()
    {
        var pulse = Spend(42, null).ToUsagePulse(Organization, Now);

        Assert.Null(pulse.SessionUsed);
        Assert.Null(pulse.SessionLimit);
        Assert.Null(pulse.SessionWindow);
        Assert.NotNull(pulse.Spend);
    }

    [Theory]
    [InlineData("42.1", "100", false, "$42.10 of $100.00 used this month")]
    [InlineData("42.1", "100", true, "$57.90 of $100.00 remaining this month")]
    [InlineData("130", "100", true, "$0.00 of $100.00 remaining this month")]
    [InlineData("0.28", "0.29", true, "$0.01 of $0.29 remaining this month")]
    [InlineData("1234.5", null, false, "$1,234.50 used this month")]
    [InlineData("1234.5", null, true, "$1,234.50 used this month")]
    [InlineData("0.00004905", null, false, "<$0.01 used this month")]
    [InlineData("1.005", null, false, "$1.01 used this month")]
    public void The_money_text_follows_the_used_or_remaining_choice(
        string spent, string? budget, bool showRemaining, string expected)
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var spend = Spend(Decimal(spent), budget is null ? null : Decimal(budget));

            Assert.Equal(expected, SpendText.Summary(spend, showRemaining));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void Breakdown_lines_tell_keys_apart_and_say_when_there_is_no_key()
    {
        var lines = SpendText.Lines(
        [
            new ApiKeySpend("Build", "aaaa", "Site", 3),
            new ApiKeySpend("build", "bbbb", "App", 2),
            new ApiKeySpend("Only", "cccc", null, 1),
            new ApiKeySpend(null, "dddd", null, 1),
            new ApiKeySpend(null, null, "Site", 1)
        ]);

        Assert.Equal(
            ["Build (aaaa)", "build (bbbb)", "Only", "Unnamed key (dddd)", "Not tied to a key"],
            lines.Select(line => line.Name));
    }

    [Fact]
    public void Tray_rows_lead_with_the_money_and_label_the_percent_as_budget()
    {
        var withBudget = Status(Spend(42.1m, 100));
        var withoutBudget = Status(Spend(42.1m, null));

        var used = TrayStatusComposer.ComposeRows([withBudget, withoutBudget], Now);
        var remaining = TrayStatusComposer.ComposeRows([withBudget], Now, showRemainingPercentages: true);

        Assert.Equal("$42.10 of $100.00 used this month  |  Budget 42% · 7.5d", used[0].WindowsText);
        Assert.Equal(42, used[0].WorstUsedPercent);
        Assert.Equal("$42.10 used this month", used[1].WindowsText);
        Assert.Null(used[1].WorstUsedPercent);
        Assert.Equal("$57.90 of $100.00 remaining this month  |  Budget 58% · 7.5d", remaining[0].WindowsText);
        Assert.Equal(TraySeverity.Unknown, TrayStatusComposer.Compose([withoutBudget], Now).Severity);
    }

    [Fact]
    public void An_organization_drives_the_shared_icon_only_when_there_is_nothing_else()
    {
        Assert.False(TrayAccountFilter.DrivesSharedIcon(Organization, [Organization, "claude:claude-1"]));
        Assert.True(TrayAccountFilter.DrivesSharedIcon("claude:claude-1", [Organization, "claude:claude-1"]));
        Assert.True(TrayAccountFilter.DrivesSharedIcon(Organization, [Organization, "openai-api:two"]));
        Assert.True(TrayAccountFilter.IsVisible(Organization, hasZaiKey: false, copilotEnabled: false));
    }

    [Fact]
    public void A_budget_alert_crosses_like_any_other_window_and_is_labelled_budget()
    {
        var tracker = new UsageAlertTracker();
        UsageAlertRule[] rules = [new(Organization, 90)];

        Assert.Empty(tracker.Observe(State(Spend(95, 100)), rules));
        Assert.Empty(tracker.Observe(State(Spend(80, 100)), rules));
        var alert = Assert.Single(tracker.Observe(State(Spend(91, 100)), rules));

        Assert.Equal("Budget", alert.WindowLabel);
        Assert.Empty(tracker.Observe(State(Spend(91, null)), rules));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(null)]
    public void Stored_spend_comes_back_until_the_month_ends(int? budget)
    {
        var snapshot = new UsageSnapshot(Now, [Entry(Spend(42.1m, budget) with { ByKey = [new ApiKeySpend("Build", "aaaa", "Site", 42.1m)] })]);

        var stored = UsageSnapshot.Parse(snapshot.Serialize(), Now)!.Entries.Single().Usage;
        var current = RestoredUsage.KeepCurrent(stored, Now, Now.AddHours(1));

        Assert.Equal(42.1m, current!.Spend!.AmountUsd);
        Assert.Equal("Build", current.Spend.ByKey!.Single().KeyName);
        Assert.Equal(budget is null ? null : 42, current.SessionUsed);
        Assert.Null(RestoredUsage.KeepCurrent(stored, Now, End));
    }

    [Fact]
    public void The_remote_snapshot_carries_the_spend_and_other_accounts_carry_none()
    {
        var spend = Spend(6, 10) with
        {
            ByKey = [new ApiKeySpend("Build", "aaaa", "Site", 3), new ApiKeySpend(null, "bbbb", null, 2), new ApiKeySpend("Old", "cccc", null, 1)]
        };
        var snapshot = RemoteSnapshotComposer.Compose(null,
        [
            new RemoteSnapshotEntry(Organization, "OpenAI", string.Empty, spend.ToUsagePulse(Organization, Now)),
            new RemoteSnapshotEntry("claude:claude-1", "Claude", "Max", new UsagePulse("claude:claude-1", Now, 5, 100, null, null, null, null))
        ], Now);

        var account = snapshot.Accounts[0];
        Assert.Equal("openai-api", account.Provider);
        Assert.Equal("Budget", Assert.Single(account.Windows).Label);
        Assert.Equal((6m, 10m), (account.Spend!.UsedUsd, account.Spend.BudgetUsd!.Value));
        Assert.Equal(["Build", "Unnamed key (bbbb)", "Old"], account.Spend.ByKey!.Select(key => key.Name));
        Assert.Null(snapshot.Accounts[1].Spend);
        Assert.Equal("Session", snapshot.Accounts[1].Windows.Single().Label);

        var shorter = RemoteSnapshotComposer.WithListedKeys(snapshot, 1).Accounts[0].Spend!;
        Assert.Equal("Build", Assert.Single(shorter.ByKey!).Name);
        Assert.Equal(new RemoteMoreKeys(2, 3), shorter.MoreKeys);
    }

    private static MonthlySpend Spend(decimal amount, decimal? budget) => new(amount, budget, Start, End);

    private static decimal Decimal(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

    private static AccountUsageStatus Status(MonthlySpend spend) =>
        AccountUsageStatus.FromUsagePulse("OpenAI", spend.ToUsagePulse(Organization, Now));

    private static UsageSnapshotEntry Entry(MonthlySpend spend) =>
        new(Organization, spend.ToUsagePulse(Organization, Now), null, Now, ReadingSource.Api, ReadingConfidence.High);

    private static PulseState State(MonthlySpend spend) => new(
        new Dictionary<string, ProviderReading>
        {
            [Organization] = new(spend.ToUsagePulse(Organization, Now), null, "OpenAI API", Now, ReadingConfidence.High, ReadingSource.Api)
        },
        Now,
        [],
        IsRefreshing: false,
        RefreshTrigger.Scheduled);
}
