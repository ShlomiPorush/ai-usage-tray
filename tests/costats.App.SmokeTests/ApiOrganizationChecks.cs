#nullable enable

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using costats.App;
using costats.App.Services;
using costats.App.ViewModels;
using costats.Application.Pulse;
using costats.Application.Security;
using costats.Application.Settings;
using costats.Core.Pulse;
using costats.Infrastructure.Providers;
using Microsoft.Extensions.Logging.Abstractions;

static class ApiOrganizationChecks
{
    private static readonly DateTimeOffset Month = new(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, TimeSpan.Zero);

    public static void Run(Func<string, string> outputPath)
    {
        var original = System.Windows.Application.Current.Resources.MergedDictionaries.ToList();
        UseTheme("Light");
        CheckDialog(outputPath);
        CheckWidget(outputPath);
        CheckSettings(outputPath);
        UseResources(original);
        Console.WriteLine("PASS: API organization dialog, widget card and breakdown, remote view account list, alerts list.");
    }

    private static void CheckDialog(Func<string, string> outputPath)
    {
        var answer = new TaskCompletionSource<OpenAiRequestStatus>();
        CancellationToken checkToken = default;
        var dialog = new AddAccountWindow
        {
            CheckOpenAiKeyAsync = (_, token) =>
            {
                checkToken = token;
                return answer.Task;
            }
        };
        dialog.Show();
        var provider = Find<ComboBox>(dialog, "ProviderBox");
        var secret = Find<PasswordBox>(dialog, "SecretBox");
        var budget = Find<TextBox>(dialog, "BudgetBox");
        var fields = Find<StackPanel>(dialog, "FieldsPanel");
        var confirm = Find<Button>(dialog, "ConfirmButton");
        var error = Find<TextBlock>(dialog, "ErrorText");

        Select(provider, "zai");
        secret.Password = "typed for another provider";
        Select(provider, "openai-api");
        Pump(dialog);
        Check(secret.Password.Length == 0, "A key typed for one provider must not be kept for another");
        Check(Find<TextBox>(dialog, "NameBox").Text == "OpenAI API", "The default name must follow the provider");
        Capture(dialog, outputPath("openai-dialog.png"));

        Click(confirm);
        Check(error.Text == "Enter the Admin key.", error.Text);
        secret.Password = "typed key";
        budget.Text = "50,5";
        Click(confirm);
        Check(error.Text.StartsWith("Enter the budget", StringComparison.Ordinal), error.Text);

        budget.Text = "50.5";
        Click(confirm);
        Pump(dialog);
        Check(!fields.IsEnabled && !confirm.IsEnabled, "Fields and the save button must be locked during the check");
        answer.SetResult(OpenAiRequestStatus.Rejected);
        Pump(dialog);
        Check(fields.IsEnabled && confirm.IsEnabled && dialog.IsVisible, "A rejected key must keep the dialog open");
        Check(error.IsVisible && error.Text.StartsWith("OpenAI did not accept", StringComparison.Ordinal), error.Text);
        Check(dialog.MonthlyBudgetUsd == 50.5m, "The budget must be read from the box");

        answer = new TaskCompletionSource<OpenAiRequestStatus>();
        Click(confirm);
        dialog.Close();
        Check(checkToken.IsCancellationRequested, "Closing the dialog must cancel the check");

        var edit = new AddAccountWindow("openai-api", "Work", null, null, 20.5m);
        edit.Show();
        Pump(edit);
        Check(Find<TextBox>(edit, "BudgetBox").Text == "20.5" && Find<TextBox>(edit, "NameBox").Text == "Work",
            "Edit must show the current name and budget");
        edit.Close();
    }

    private static void CheckWidget(Func<string, string> outputPath)
    {
        var settings = new AppSettings { HotkeyEnabled = false, ShowOverviewResetTimes = true };
        var orchestrator = new ScriptedOrchestrator();
        var viewModel = new PulseViewModel(orchestrator, settings, [], new NamedSources(), new ScriptedAnalytics());
        var widget = new GlassWidgetWindow(viewModel, null!, null!, null!, settings, null!, null!, orchestrator);
        widget.Show();

        var keys = Enumerable.Range(1, 30)
            .Select(index => new ApiKeySpend(index == 4 ? null : $"Service {index}", $"k{index:000}", index % 2 == 0 ? "Website" : "Mobile app", 31 - index))
            .Append(new ApiKeySpend(null, null, "Website", 0.004m))
            .ToList();
        foreach (var showRemaining in new[] { false, true })
        {
            settings.ShowRemainingPercentages = showRemaining;
            orchestrator.Publish(State(
                ("claude:claude-1", new UsagePulse("claude:claude-1", DateTimeOffset.UtcNow, 30, 100, 60, 100, new QuotaWindow(TimeSpan.FromHours(5), DateTimeOffset.UtcNow.AddHours(2)), new QuotaWindow(TimeSpan.FromDays(7), DateTimeOffset.UtcNow.AddDays(3)))),
                ("openai-api:budget", Spend(465, 600, keys)),
                ("openai-api:open", Spend(12.3m, null, [])),
                ("openai-api:partial", Spend(1, 10, null)),
                ("openai-api:failed", null)));
            Pump(widget);

            var mode = showRemaining ? "remaining" : "used";
            var withBudget = Card(viewModel, "openai-api:budget");
            var withoutBudget = Card(viewModel, "openai-api:open");
            Check(withBudget.StatusSummary == (showRemaining ? "$135.00 of $600.00 remaining this month" : "$465.00 of $600.00 used this month"), withBudget.StatusSummary);
            Check(withBudget is { SessionLabel: "Budget", ShowStatusLine: true }, "A budget card shows its row and the money line");
            Check(withoutBudget is { HasSessionData: false, OverallStatusColor: "#64748B", OverallStatusText: "", ShowStatusLine: true, HasSpendBreakdown: false },
                "A card without a budget has a neutral dot and no percent row");
            Check(Card(viewModel, "openai-api:partial") is { HasSpendBreakdown: true, SpendRows.Count: 0 }, "A missing breakdown says so");
            Check(Card(viewModel, "claude:claude-1") is { SessionLabel: "Session", ShowStatusLine: false, HasSpendBreakdown: false }, "Other accounts must not change");
            CaptureThemes(widget, outputPath, $"openai-overview-{mode}");

            viewModel.OpenAccountCommand.Execute(withBudget);
            Pump(widget);
            var breakdown = Find<ScrollViewer>(widget, "SpendBreakdown");
            Check(breakdown.ActualHeight <= 260 && breakdown.ScrollableHeight > 0, "A long breakdown must scroll");
            CaptureThemes(widget, outputPath, $"openai-detail-{mode}");
            viewModel.OpenAccountCommand.Execute(Card(viewModel, "openai-api:partial"));
            Pump(widget);
            CaptureThemes(widget, outputPath, $"openai-partial-{mode}");
            viewModel.BackToOverviewCommand.Execute(null);
        }

        widget.Hide();
    }

    private static void CheckSettings(Func<string, string> outputPath)
    {
        var settings = new AppSettings
        {
            HotkeyEnabled = false,
            RemoteViewEnabled = true,
            DefaultRemoteViewUploadUrl = "https://relay.example.invalid",
            UsageAlertsEnabled = true,
            Accounts =
            [
                new() { Id = "claude-1", Type = "claude", DisplayName = "Claude", ConfigDir = @"T:\none" },
                new() { Id = "claude-2", Type = "claude", DisplayName = "Claude Work", ConfigDir = @"T:\none2" }
            ]
        };
        var vault = new MemoryVault();
        var organizations = new ApiOrganizationStore(settings, vault);
        var viewModel = new SettingsViewModel(
            new NoSettingsStore(), settings, new ScriptedOrchestrator(), vault,
            new CopilotUsageFetcher(NullLogger<CopilotUsageFetcher>.Instance),
            new HotkeyService(settings, NullLogger<HotkeyService>.Instance),
            new ScriptedAnalytics(),
            apiOrganizations: organizations);
        var hintWithoutOrganizations = viewModel.RemoteViewHint;
        viewModel.AddApiOrganizationAsync("Work API", 50, "key").GetAwaiter().GetResult();
        viewModel.AddApiOrganizationAsync("Side API", null, "key").GetAwaiter().GetResult();
        Check(viewModel.AccountsRestartMessage == "OpenAI API organization added.", viewModel.AccountsRestartMessage);
        Check(viewModel.RemoteViewHint.StartsWith(hintWithoutOrganizations, StringComparison.Ordinal) &&
              viewModel.RemoteViewHint.Contains("names of API keys and projects", StringComparison.Ordinal),
            "The remote view text must say what an organization adds");

        var window = new SettingsWindow(viewModel);
        window.Show();
        Find<RadioButton>(window, "AccountsNavItem").IsChecked = true;
        Pump(window);
        Capture(window, outputPath("openai-settings-accounts.png"));
        Find<RadioButton>(window, "AlertsNavItem").IsChecked = true;
        Pump(window);
        Capture(window, outputPath("openai-settings-alerts.png"));
        Find<RadioButton>(window, "RemoteViewNavItem").IsChecked = true;
        Pump(window);
        var list = Find<ItemsControl>(window, "RemoteViewAccountList");
        Check(list.IsVisible && list.Items.Count == 4, $"Remote view accounts: {list.Items.Count}");
        Check(viewModel.ProviderRows.Single(row => row.Name == "Side API").HasUsageAlerts == false, "No alert row without a budget");

        ProviderRowViewModel Row(string name) => viewModel.ProviderRows.Single(row => row.Name == name);
        viewModel.ToggleRemoteViewAccountCommand.Execute(Row("Claude Work"));
        viewModel.ToggleRemoteViewAccountCommand.Execute(Row("Side API"));
        Pump(window);
        list.BringIntoView();
        Pump(window);
        Capture(window, outputPath("openai-settings-remote.png"));
        viewModel.ToggleRemoteViewAccountCommand.Execute(Row("Claude"));
        viewModel.ToggleRemoteViewAccountCommand.Execute(Row("Work API"));
        Check(Row("Work API") is { IsShownInRemoteView: true, CanChangeRemoteViewSelection: false }, "The last shown account must stay selected");

        viewModel.RemoveProviderRowCommand.Execute(Row("Claude Work"));
        Check(!settings.IsShownInRemoteView("claude:claude-2"), "A removed account's hidden id must stay hidden");
        viewModel.AddAccountFromDialog("claude", "Claude New", @"T:\none3");
        Check(settings.Accounts.Single(account => account.DisplayName == "Claude New").Id == "claude-3", "A hidden id must not be given to a new account");
        Check(Row("Claude New").IsShownInRemoteView, "A new account starts shown");

        viewModel.SetPrimaryRowCommand.Execute(Row("Work API"));
        viewModel.RemoveProviderRowCommand.Execute(Row("Work API"));
        Check(settings.PrimaryAccountId is null && settings.ApiOrganizations.Count == 1 && vault.Secrets.Count == 1,
            "Removing an organization removes its key and its primary mark");
        window.Hide();
    }

    private static UsagePulse Spend(decimal amount, decimal? budget, IReadOnlyList<ApiKeySpend>? byKey) =>
        new MonthlySpend(amount, budget, Month, Month.AddMonths(1), byKey).ToUsagePulse("openai-api:any", DateTimeOffset.UtcNow);

    private static PulseState State(params (string Id, UsagePulse? Usage)[] accounts) => new(
        accounts.ToDictionary(
            account => account.Id,
            account => new ProviderReading(
                account.Usage,
                null,
                account.Usage is null ? OpenAiSpendSource.RejectedKeyText : "OpenAI API",
                DateTimeOffset.UtcNow,
                ReadingConfidence.High,
                ReadingSource.Api)),
        DateTimeOffset.UtcNow,
        [],
        false,
        RefreshTrigger.Manual);

    private static ProviderPulseViewModel Card(PulseViewModel viewModel, string providerId) =>
        viewModel.Providers.Single(provider => provider.ProviderId == providerId);

    private static T Find<T>(Window window, string name) where T : class =>
        window.FindName(name) as T ?? throw new Exception($"{name} is missing");

    private static void Select(ComboBox box, string tag) =>
        box.SelectedItem = box.Items.Cast<ComboBoxItem>().Single(item => (string)item.Tag == tag);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Pump(Window window)
    {
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void CaptureThemes(Window window, Func<string, string> outputPath, string name)
    {
        foreach (var theme in new[] { "Light", "DarkNeutralCharcoal" })
        {
            UseTheme(theme);
            Pump(window);
            Capture(window, outputPath($"{name}-{theme}.png"));
        }
    }

    private static void UseTheme(string theme) =>
        UseResources(new[] { $"Theme{theme}", "Controls" }
            .Select(name => new ResourceDictionary { Source = new Uri($"/AIUsageTray;component/Themes/{name}.xaml", UriKind.Relative) }));

    private static void UseResources(IEnumerable<ResourceDictionary> resources)
    {
        var dictionaries = System.Windows.Application.Current.Resources.MergedDictionaries;
        dictionaries.Clear();
        foreach (var dictionary in resources)
        {
            dictionaries.Add(dictionary);
        }
    }

    private static void Capture(Window window, string path)
    {
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private sealed class ScriptedOrchestrator : IPulseOrchestrator
    {
        private readonly PulseBroadcaster _stream = new();

        public IObservable<PulseState> PulseStream => _stream;
        public PulseState? CurrentState => null;
        public void Publish(PulseState state) => _stream.Publish(state);
        public Task RefreshOnceAsync(RefreshTrigger trigger, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RefreshIfStaleAsync(TimeSpan maxAge, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RefreshProviderAsync(string providerId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<ProviderRefreshResult> RefreshProviderForVerificationAsync(string providerId, CancellationToken cancellationToken) =>
            Task.FromResult(ProviderRefreshResult.Failure());
        public bool IsFullRefreshStale(TimeSpan maxAge) => false;
        public void RepublishLastState()
        {
        }

        public void UpdateRefreshInterval(TimeSpan interval)
        {
        }
    }

    private sealed class NamedSources : IAccountSourceRegistry
    {
        public IReadOnlyList<ISignalSource> Current { get; } =
        [
            new Named("claude:claude-1", "Claude"),
            new Named("openai-api:budget", "Work API"),
            new Named("openai-api:open", "Side project"),
            new Named("openai-api:partial", "Partial"),
            new Named("openai-api:failed", "Expired key")
        ];

        public void Reload()
        {
        }

        private sealed class Named(string id, string name) : ISignalSource
        {
            public ProviderProfile Profile { get; } = new(id, name, "#000000");
            public Task<ProviderReading> ReadAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        }
    }

    private sealed class NoSettingsStore : ISettingsStore
    {
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(new AppSettings());
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class MemoryVault : ICredentialVault
    {
        public Dictionary<string, string> Secrets { get; } = [];

        public Task SaveAsync(string key, string secret, CancellationToken cancellationToken)
        {
            Secrets[key] = secret;
            return Task.CompletedTask;
        }

        public Task<string?> LoadAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult(Secrets.GetValueOrDefault(key));

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            Secrets.Remove(key);
            return Task.CompletedTask;
        }
    }
}
