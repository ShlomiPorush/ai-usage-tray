using costats.App.ViewModels;
using costats.Core.Pulse;
using costats.Infrastructure.Providers;
using Xunit;

namespace costats.Core.Tests.Providers;

public sealed class ResetCreditsViewModelTests : IDisposable
{
    // Redemption persists idempotency keys, so keep the real application data
    // folder out of the test run.
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "costats-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void English_ui_keeps_dates_readable_under_a_Hebrew_system_culture()
    {
        var original = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new("he-IL");
            var row = new ResetCreditRow(ResetClientFake.Credit("test") with
            {
                GrantedAt = new DateTimeOffset(2026, 9, 4, 12, 0, 0, TimeSpan.Zero),
                ExpiresAt = new DateTimeOffset(2026, 10, 4, 12, 0, 0, TimeSpan.Zero)
            });
            Assert.StartsWith("Granted Sep 4, 2026", row.GrantedText);
            Assert.StartsWith("Expires Oct 4, 2026", row.ExpiryText);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = original; }
    }

    [Fact]
    public async Task Loading_and_reviewing_do_not_consume_and_selection_change_cancels_confirmation()
    {
        var fake = new ResetClientFake();
        var vm = Create(fake);
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.Credits.Count);
        Assert.Null(vm.SelectedCredit);
        Assert.False(vm.ReviewCommand.CanExecute(null));
        vm.SelectedCredit = vm.Credits[1];
        vm.ReviewCommand.Execute(null);
        Assert.True(vm.IsConfirming);
        Assert.Contains("Account B", vm.ConfirmationText);
        Assert.Contains("Reset second", vm.ConfirmationText);
        Assert.Empty(fake.Calls);
        vm.SelectedCredit = vm.Credits[0];
        Assert.False(vm.IsConfirming);
        Assert.False(vm.ConfirmCommand.CanExecute(null));
    }

    [Fact]
    public async Task Partial_bank_is_shown_but_cannot_be_used()
    {
        var fake = new ResetClientFake { Snapshot = ResetClientFake.FullBank() with { ResetCreditsAvailable = 3 } };
        var vm = Create(fake);
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.SelectedCredit = vm.Credits[0];
        Assert.Contains("2 of 3", vm.Summary);
        Assert.False(vm.ReviewCommand.CanExecute(null));
        await vm.ConfirmCommand.ExecuteAsync(null);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task Confirm_locks_interaction_and_refreshes_bank_and_usage()
    {
        var fake = new ResetClientFake { Pending = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var refreshes = 0;
        var vm = new ResetCreditsViewModel(
            "Account B", Gateway(fake), () =>
            {
                refreshes++;
                return Task.FromResult<ProviderReading?>(Reading(DateTimeOffset.UtcNow, [ResetClientFake.Credit("first")]));
            });
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.SelectedCredit = vm.Credits[1];
        vm.ReviewCommand.Execute(null);
        var confirmation = vm.ConfirmCommand.ExecuteAsync(null);
        Assert.True(vm.IsBusy);
        Assert.False(vm.CanInteract);
        Assert.False(vm.RefreshCommand.CanExecute(null));
        Assert.False(vm.ConfirmCommand.CanExecute(null));
        fake.Pending.SetResult(ResetCreditOutcome.Reset);
        await confirmation;
        Assert.False(vm.IsBusy);
        Assert.Null(vm.SelectedCredit);
        Assert.Equal("first", Assert.Single(vm.Credits).Credit.Id);
        Assert.Equal(1, refreshes);
        Assert.Equal(ReadsBeforeRedemption, fake.Reads);
        Assert.Equal("second", Assert.Single(fake.Calls).Credit);
        Assert.Contains("Reset used", vm.Status);
    }

    [Fact]
    public async Task Failed_refresh_clears_stale_selection_and_bank()
    {
        var fake = new ResetClientFake();
        var vm = Create(fake);
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.SelectedCredit = vm.Credits[0];
        vm.ReviewCommand.Execute(null);
        fake.Snapshot = null;
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Empty(vm.Credits);
        Assert.Null(vm.SelectedCredit);
        Assert.False(vm.IsConfirming);
        Assert.False(vm.ReviewCommand.CanExecute(null));
        Assert.Empty(fake.Calls);
    }

    public static TheoryData<ProviderReading?> ReadingsFromBeforeTheRedemption => new()
    {
        (ProviderReading?)null,
        Reading(DateTimeOffset.UtcNow.AddMinutes(-1), [ResetClientFake.Credit("second")]),
        Reading(DateTimeOffset.UtcNow, null) with { Usage = null }
    };

    [Theory]
    [MemberData(nameof(ReadingsFromBeforeTheRedemption))]
    public async Task A_used_reset_is_reported_even_when_the_refresh_after_it_is_refused(ProviderReading? reading)
    {
        var fake = new ResetClientFake();
        var vm = await RedeemSecond(fake, reading);
        Assert.Equal("Reset used. The widget will show the updated usage in a few minutes.", vm.Summary);
        Assert.Empty(vm.Status);
        Assert.Empty(vm.Credits);
        Assert.False(vm.IsBusy);
        Assert.Equal(ReadsBeforeRedemption, fake.Reads);
    }

    [Theory]
    [InlineData(ResetCreditOutcome.Unknown)]
    [InlineData(ResetCreditOutcome.NothingToReset)]
    [InlineData(ResetCreditOutcome.Cooldown)]
    public async Task An_unused_or_uncertain_reset_is_never_reported_as_used_when_the_refresh_is_refused(
        ResetCreditOutcome outcome)
    {
        var vm = await RedeemSecond(new ResetClientFake { Outcome = outcome }, null);
        Assert.StartsWith("Could not load resets", vm.Summary);
        Assert.NotEmpty(vm.Status);
        Assert.DoesNotContain("Reset used", vm.Summary + vm.Status);
    }

    [Fact]
    public async Task The_last_reset_leaves_an_empty_list_after_a_fresh_refresh()
    {
        var vm = await RedeemSecond(new ResetClientFake(), Reading(DateTimeOffset.MaxValue, []));
        Assert.Equal("No resets available in this account.", vm.Summary);
        Assert.Contains("Reset used", vm.Status);
    }

    [Fact]
    public async Task A_sign_in_that_ended_during_the_redemption_is_reported()
    {
        var vm = await RedeemSecond(new ResetClientFake(), Reading(DateTimeOffset.UtcNow, null) with
        {
            Usage = null,
            AuthenticationState = ProviderAuthenticationState.SignInRequired
        });
        Assert.StartsWith("Sign in to this account again", vm.Summary);
        Assert.Contains("Reset used", vm.Status);
    }

    [Fact]
    public async Task An_account_check_that_fails_before_the_redemption_sends_nothing_more_and_keeps_the_list()
    {
        var fake = new ResetClientFake();
        var refreshes = 0;
        var vm = new ResetCreditsViewModel("Account B", Gateway(fake), () =>
        {
            refreshes++;
            return Task.FromResult<ProviderReading?>(null);
        });
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.SelectedCredit = vm.Credits[1];
        vm.ReviewCommand.Execute(null);
        fake.Snapshot = null;
        await vm.ConfirmCommand.ExecuteAsync(null);
        Assert.Empty(fake.Calls);
        Assert.Equal(0, refreshes);
        Assert.Equal(2, vm.Credits.Count);
        Assert.Contains("Nothing was used", vm.Status);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Missing_reset_details_are_never_shown_as_an_empty_list()
    {
        var vm = await RedeemSecond(new ResetClientFake(), Reading(DateTimeOffset.MaxValue, null));
        Assert.StartsWith("Reset details are unavailable", vm.Summary);
    }

    private const int ReadsBeforeRedemption = 2;

    private CodexResetCreditGateway Gateway(ResetClientFake fake) =>
        new("account-b", new CodexResetCreditService(fake, fake, _root));

    private async Task<ResetCreditsViewModel> RedeemSecond(ResetClientFake fake, ProviderReading? readingAfter)
    {
        var vm = new ResetCreditsViewModel(
            "Account B", Gateway(fake), () => Task.FromResult(readingAfter));
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.SelectedCredit = vm.Credits.Single(row => row.Credit.Id == "second");
        vm.ReviewCommand.Execute(null);
        await vm.ConfirmCommand.ExecuteAsync(null);
        return vm;
    }

    private static ProviderReading Reading(DateTimeOffset capturedAt, IReadOnlyList<ResetCredit>? credits) => new(
        new UsagePulse("codex:account-b", capturedAt, 0, 100, 0, 100, null, null)
        {
            ResetCreditsAvailable = credits?.Count ?? 0,
            ResetCredits = credits
        },
        null, null, capturedAt, ReadingConfidence.High, ReadingSource.Api, ProviderAuthenticationState.Authenticated);

    private ResetCreditsViewModel Create(ResetClientFake fake) =>
        new("Account B", Gateway(fake), () => Task.FromResult<ProviderReading?>(null));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Temp cleanup is best effort.
        }
    }
}
