using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using costats.App.Services;
using costats.App.Services.Diagnostics;
using costats.App.Services.Updates;
using costats.Application.Diagnostics;
using costats.Application.Pulse;
using costats.Application.RemoteView;
using costats.Application.Security;
using costats.Application.SessionActivation;
using costats.Application.Settings;
using costats.Application.Windowing;
using costats.Core.Pulse;
using costats.Core.RemoteView;
using costats.Core.Shell;
using costats.Infrastructure.Analytics;
using costats.Infrastructure.Providers;
using Microsoft.Win32;
using Serilog;
using System.Linq;

namespace costats.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject, IFloatingPanelSettings
{
    private readonly ISettingsStore _settingsStore;
    private readonly AppSettings _settings;
    private readonly IPulseOrchestrator _pulseOrchestrator;
    private readonly ICredentialVault _credentialVault;
    private readonly CopilotUsageFetcher _copilotFetcher;
    private readonly HotkeyService _hotkeyService;
    private readonly IUsageAnalyticsService _analytics;
    private readonly StartupUpdateCoordinator? _updateCoordinator;
    private AvailableUpdate? _availableUpdate;
    private readonly IAccountSourceRegistry? _accountSources;
    private readonly RemoteViewUploader? _remoteViewUploader;
    private readonly DebugLoggingController? _debugLogging;
    private readonly UsageStartupCache? _startupCache;
    private readonly ApiOrganizationStore? _apiOrganizations;
    private readonly OpenAiOrganizationClient? _openAiClient;
    private bool _suppressDebugLoggingChange;
    private bool _suppressHotkeyChange;
    private bool _isApplyingImport;
    private SettingsExportFile? _pendingImport;
    private const string StartupRegistryKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    // Renamed from "costats" so the entry does not collide with upstream builds.
    private const string AppName = "AiUsageTray";
    private const string StartupShortcutName = "AI Usage Tray.lnk";

    public SettingsViewModel(
        ISettingsStore settingsStore,
        AppSettings settings,
        IPulseOrchestrator pulseOrchestrator,
        ICredentialVault credentialVault,
        CopilotUsageFetcher copilotFetcher,
        HotkeyService hotkeyService,
        IUsageAnalyticsService analytics,
        IAccountSourceRegistry? accountSources = null,
        StartupUpdateCoordinator? updateCoordinator = null,
        RemoteViewUploader? remoteViewUploader = null,
        DebugLoggingController? debugLogging = null,
        UsageStartupCache? startupCache = null,
        ApiOrganizationStore? apiOrganizations = null,
        OpenAiOrganizationClient? openAiClient = null)
    {
        _settingsStore = settingsStore;
        _settings = settings;
        _pulseOrchestrator = pulseOrchestrator;
        _accountSources = accountSources;
        _credentialVault = credentialVault;
        _copilotFetcher = copilotFetcher;
        _hotkeyService = hotkeyService;
        _analytics = analytics;
        _updateCoordinator = updateCoordinator;
        _remoteViewUploader = remoteViewUploader;
        _debugLogging = debugLogging;
        _startupCache = startupCache;
        _apiOrganizations = apiOrganizations;
        _openAiClient = openAiClient;

        refreshMinutes = settings.RefreshMinutes;
        startAtLogin = GetStartupRegistryValue();
        hotkeyEnabled = settings.HotkeyEnabled;
        hotkey = settings.Hotkey;
        automaticUpdateChecksEnabled = settings.AutomaticUpdateChecksEnabled;
        debugLoggingEnabled = settings.DebugLoggingEnabled;
        if (_debugLogging is not null)
        {
            // Auto-expiry runs on a timer thread; the checkbox follows it.
            _debugLogging.StateChanged += (_, _) =>
                System.Windows.Application.Current?.Dispatcher.InvokeAsync(SyncDebugLoggingFromController);
        }

        _settings.Accounts = settings.GetEffectiveAccounts().ToList();
        RebuildProviderRows();

        copilotEnabled = settings.CopilotEnabled;
        showOverviewResetTimes = settings.ShowOverviewResetTimes;
        showRemainingPercentages = settings.ShowRemainingPercentages;
        showWeeklyBeforeSession = settings.ShowWeeklyBeforeSession;
        showFloatingStatusPanel = settings.ShowFloatingStatusPanel;
        floatingPanelPosition = settings.FloatingPanelPosition;
        usageAlertsEnabled = settings.UsageAlertsEnabled;
        usageResetAlertsEnabled = settings.UsageResetAlertsEnabled;
        sessionActivationScheduleEnabled = settings.SessionActivationScheduleEnabled;
        if (!settings.HasZaiCodingKey)
        {
            // Never let a previously saved toggle become active later merely
            // because a coding-plan key was added.
            settings.AutoStartZaiFiveHourWindow = false;
        }
        autoStartZaiFiveHourWindow = settings.AutoStartZaiFiveHourWindow;

        remoteViewEnabled = settings.RemoteViewEnabled;
        remoteViewShareUsage = settings.RemoteViewShareUsage;
        remoteViewUploadUrl = settings.RemoteViewUploadUrl ?? string.Empty;
        remoteViewPageUrl = settings.RemoteViewPageUrl ?? string.Empty;
        remoteViewMessage = DescribeRemoteViewUrlProblems();
        if (_remoteViewUploader is not null)
        {
            remoteUsageStatus = _remoteViewUploader.Sharing.Status;
            // The status changes on the sharing timer's thread.
            _remoteViewUploader.Sharing.StatusChanged += (_, _) =>
                System.Windows.Application.Current?.Dispatcher.InvokeAsync(
                    () => RemoteUsageStatus = _remoteViewUploader.Sharing.Status);
        }

        _ = LoadCopilotTokenStatusAsync();
        RefreshUsageCacheInfo();
        RefreshUpdateAvailability();
    }

    [ObservableProperty]
    private int refreshMinutes;

    [ObservableProperty]
    private bool startAtLogin;

    [ObservableProperty]
    private bool hotkeyEnabled;

    [ObservableProperty]
    private string hotkey = "Ctrl+Alt+U";

    [ObservableProperty]
    private string hotkeyStatus = string.Empty;

    [ObservableProperty]
    private bool automaticUpdateChecksEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DebugLoggingStatus))]
    [NotifyCanExecuteChangedFor(nameof(OpenDebugLogFolderCommand))]
    private bool debugLoggingEnabled;

    /// <summary>When debug logging switches itself off, shown while it is on.</summary>
    public string DebugLoggingStatus =>
        DebugLoggingEnabled && _debugLogging?.ExpiresAt is { } expiresAt
            ? DebugLoggingPolicy.FormatStatus(expiresAt.ToLocalTime())
            : string.Empty;

    [ObservableProperty]
    private string usageCacheSummary = string.Empty;

    [ObservableProperty]
    private bool isClearingUsageCache;

    [ObservableProperty]
    private bool showRemainingPercentages;

    [ObservableProperty]
    private bool showWeeklyBeforeSession;

    [ObservableProperty]
    private bool showFloatingStatusPanel;

    [ObservableProperty]
    private string floatingPanelPosition = FloatingPanelPlacementCalculator.BottomRightSetting;

    [ObservableProperty]
    private bool usageAlertsEnabled;

    [ObservableProperty]
    private bool usageResetAlertsEnabled;

    [ObservableProperty]
    private bool autoStartZaiFiveHourWindow;

    [ObservableProperty]
    private bool sessionActivationScheduleEnabled;

    public bool CanAutoStartZaiFiveHourWindow => _settings.HasZaiCodingKey;

    /// <summary>One row per monitored provider: Claude/Codex accounts plus Z.AI and Copilot when configured.</summary>
    public System.Collections.ObjectModel.ObservableCollection<ProviderRowViewModel> ProviderRows { get; } = new();

    public System.Collections.ObjectModel.ObservableCollection<SessionAutoStartGroupViewModel> SessionAutoStartGroups { get; } = new();

    [ObservableProperty]
    private string accountsRestartMessage = string.Empty;

    [ObservableProperty]
    private bool isCheckingForUpdates;

    [ObservableProperty]
    private bool isInstallingUpdate;

    [ObservableProperty]
    private string updateStatusText = string.Empty;

    [ObservableProperty]
    private bool hasAvailableUpdate;

    [ObservableProperty]
    private string availableUpdateVersion = string.Empty;

    [ObservableProperty]
    private string availableUpdateNotes = string.Empty;

    [ObservableProperty]
    private bool isUpdateProgressVisible;

    [ObservableProperty]
    private bool isUpdateProgressIndeterminate;

    [ObservableProperty]
    private double updateProgressPercent;

    public bool IsUpdateBusy => IsCheckingForUpdates || IsInstallingUpdate;

    /// <summary>True for a winget install: updates come from winget, not from the app.</summary>
    public bool UpdatesManagedByWinget => _updateCoordinator?.UpdatesManagedByWinget == true;

    public string WingetUpgradeCommand => WingetInstall.UpgradeCommand;

    partial void OnIsCheckingForUpdatesChanged(bool value) => OnPropertyChanged(nameof(IsUpdateBusy));

    partial void OnIsInstallingUpdateChanged(bool value) => OnPropertyChanged(nameof(IsUpdateBusy));

    public event EventHandler? ManualUpdateAvailable;

    public event EventHandler? TestNotificationRequested;

    [ObservableProperty]
    private bool copilotEnabled;

    [ObservableProperty]
    private bool showOverviewResetTimes;

    [ObservableProperty]
    private bool remoteViewEnabled;

    /// <summary>Also share the Usage window's report on the remote view.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemoteViewHint))]
    private bool remoteViewShareUsage;

    /// <summary>
    /// One line under the usage sharing checkbox when sharing cannot run,
    /// such as a time zone without an IANA name. Empty means nothing to say.
    /// </summary>
    [ObservableProperty]
    private string remoteUsageStatus = string.Empty;

    [ObservableProperty]
    private string remoteViewUploadUrl = string.Empty;

    [ObservableProperty]
    private string remoteViewPageUrl = string.Empty;

    /// <summary>
    /// One short line under the Remote view section: a rejected endpoint URL, or
    /// the result of the last "New link" / turn-off action. Empty means nothing
    /// to say.
    /// </summary>
    [ObservableProperty]
    private string remoteViewMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRemoteViewQrCode))]
    private ImageSource? remoteViewQrImage;

    public bool HasRemoteViewQrCode => RemoteViewQrImage is not null;

    /// <summary>
    /// The link to open on a phone: the viewer page plus the read id derived
    /// from the write id. Empty until both exist.
    /// </summary>
    public string ShareLink => _settings.RemoteViewShareLink ?? string.Empty;

    /// <summary>
    /// The endpoint boxes only appear on builds that ship without a remote-view
    /// service; otherwise remote view is a single checkbox and power users
    /// override the URLs by hand in settings.json.
    /// </summary>
    public bool ShowRemoteViewUrlFields => !_settings.HasRemoteViewDefaults;

    /// <summary>
    /// Explains what leaves the machine, worded for the endpoint actually in
    /// use: the shipped relay, a self-hosted one, or nothing at all when the
    /// configured upload endpoint was rejected and uploads are off.
    /// </summary>
    public string RemoteViewHint
    {
        get
        {
            var hasApiOrganizations = _settings.GetSupportedApiOrganizations().Count > 0;
            var apiOrganizationHint = hasApiOrganizations
                ? " For API organizations it also sends the monthly spend, the budget, and the names of API keys and projects."
                : string.Empty;
            var endpoint = _settings.EffectiveRemoteViewUploadUrl;
            if (endpoint is null)
            {
                // Point at the box only on builds that show one; otherwise the
                // only place this value can live is the settings file.
                return ShowRemoteViewUrlFields
                    ? "Nothing is uploaded: the upload endpoint is not a valid https address. Fix it below to start uploading."
                    : "Nothing is uploaded: the upload endpoint in settings.json is not a valid https address. Fix it, or remove it to use the built-in relay.";
            }

            var builtIn = string.Equals(endpoint, RemoteViewEndpoints.Normalize(_settings.DefaultRemoteViewUploadUrl), StringComparison.OrdinalIgnoreCase);
            if (_settings.RemoteViewEnabled && _settings.RemoteViewShareUsage)
            {
                // "No tokens" would be wrong here: token counts are part of
                // the shared usage report.
                return (builtIn
                        ? "After each refresh, uploads a small snapshot to the built-in relay: provider, account nickname, plan, usage percentages and reset times. "
                        : "After each refresh, uploads a small snapshot to your endpoint: provider, account nickname, plan, usage percentages and reset times. ") +
                    "Usage sharing also uploads token counts, request counts and estimated cost per day and per hour, by account nickname and model id. " +
                    (hasApiOrganizations
                        ? "Prompts, file paths and credentials are never sent. "
                        : "Prompts, file paths, project names and credentials are never sent. ") +
                    (builtIn
                        ? "The share link is read-only, and the data expires server-side after about a week without updates."
                        : "The data expires server-side after about a week without updates.") +
                    apiOrganizationHint;
            }

            return (builtIn
                ? "After each refresh, uploads a small snapshot to the built-in relay: provider, account nickname, plan, usage percentages and reset times. No tokens, credentials or folder paths are sent. The share link is read-only, and the snapshot expires server-side after about a week without updates."
                : "After each refresh, uploads a small snapshot to your endpoint: provider, account nickname, plan, usage percentages and reset times. No tokens, credentials or folder paths are sent. The snapshot expires server-side after about a week without updates.") +
                apiOrganizationHint;
        }
    }

    public static IReadOnlyList<ThemeOption> ThemeOptions { get; } =
    [
        new ThemeOption(Services.ThemeService.SystemTheme, "Follow system"),
        new ThemeOption(Services.ThemeService.LightTheme, "Light"),
        new ThemeOption(Services.ThemeService.DarkTheme, "Dark"),
    ];

    public static IReadOnlyList<ThemeOption> DarkPaletteOptions { get; } =
    [
        new ThemeOption(Services.ThemeService.NeutralCharcoalPalette, "Neutral charcoal"),
        new ThemeOption(Services.ThemeService.BlueSteelPalette, "Blue steel"),
    ];

    public static IReadOnlyList<FloatingPanelPositionOption> FloatingPanelPositionOptions { get; } =
    [
        new(FloatingPanelPlacementCalculator.BottomRightSetting, "Bottom right"),
        new(FloatingPanelPlacementCalculator.BottomLeftSetting, "Bottom left"),
        new(FloatingPanelPlacementCalculator.TopRightSetting, "Top right"),
        new(FloatingPanelPlacementCalculator.TopLeftSetting, "Top left")
    ];

    public static IReadOnlyList<SessionActivationHourOption> SessionActivationHourOptions { get; } =
        Enumerable.Range(0, 24)
            .Select(hour => new SessionActivationHourOption(hour, $"{hour:D2}:00"))
            .ToArray();

    public SessionActivationHourOption SelectedSessionActivationScheduleStart
    {
        get => FindSessionActivationHour(_settings.SessionActivationScheduleStartHour, fallbackHour: 6);
        set
        {
            if (value is null || _settings.SessionActivationScheduleStartHour == value.Hour)
            {
                return;
            }

            _settings.SessionActivationScheduleStartHour = value.Hour;
            SaveSettingsInBackground();
            OnPropertyChanged();
            NotifySessionActivationScheduleDescriptionChanged();
        }
    }

    public SessionActivationHourOption SelectedSessionActivationScheduleEnd
    {
        get => FindSessionActivationHour(_settings.SessionActivationScheduleEndHour, fallbackHour: 18);
        set
        {
            if (value is null || _settings.SessionActivationScheduleEndHour == value.Hour)
            {
                return;
            }

            _settings.SessionActivationScheduleEndHour = value.Hour;
            SaveSettingsInBackground();
            OnPropertyChanged();
            NotifySessionActivationScheduleDescriptionChanged();
        }
    }

    public string SessionActivationScheduleDescription =>
        $"New windows may start from {SelectedSessionActivationScheduleStart.Label} until {SelectedSessionActivationScheduleEnd.Label}, using this PC's local time.";

    public bool HasInvalidSessionActivationSchedule =>
        SessionActivationScheduleEnabled &&
        (!SessionActivationSchedule.IsValidHour(_settings.SessionActivationScheduleStartHour) ||
         !SessionActivationSchedule.IsValidHour(_settings.SessionActivationScheduleEndHour) ||
         _settings.SessionActivationScheduleStartHour == _settings.SessionActivationScheduleEndHour);

    public ThemeOption SelectedTheme
    {
        get => ThemeOptions.FirstOrDefault(o =>
                   string.Equals(o.Value, _settings.Theme, StringComparison.OrdinalIgnoreCase))
               ?? ThemeOptions[0];
        set
        {
            if (value is null || string.Equals(_settings.Theme, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _settings.Theme = value.Value;
            SaveSettingsInBackground();
            Services.ThemeService.Apply(value.Value, _settings.DarkPalette);
            _pulseOrchestrator.RepublishLastState();
            OnPropertyChanged();
        }
    }

    public ThemeOption SelectedDarkPalette
    {
        get => DarkPaletteOptions.FirstOrDefault(o =>
                   string.Equals(o.Value, _settings.DarkPalette, StringComparison.OrdinalIgnoreCase))
               ?? DarkPaletteOptions[0];
        set
        {
            if (value is null || string.Equals(_settings.DarkPalette, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _settings.DarkPalette = value.Value;
            SaveSettingsInBackground();
            Services.ThemeService.Apply(_settings.Theme, value.Value);
            _pulseOrchestrator.RepublishLastState();
            OnPropertyChanged();
        }
    }

    [ObservableProperty]
    private bool hasCopilotToken;

    [ObservableProperty]
    private string copilotTokenStatus = string.Empty;

    [ObservableProperty]
    private bool isCopilotTokenBusy;

    public string Version { get; } =
        (Assembly.GetEntryAssembly()?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion ?? "unknown")
        .Split('+')[0];

    public static IReadOnlyList<RefreshOption> RefreshOptions { get; } = new[]
    {
        new RefreshOption(1, "1 minute"),
        new RefreshOption(2, "2 minutes"),
        new RefreshOption(3, "3 minutes"),
        new RefreshOption(5, "5 minutes"),
        new RefreshOption(10, "10 minutes"),
        new RefreshOption(15, "15 minutes"),
    };

    public RefreshOption SelectedRefreshOption
    {
        get => RefreshOptions.FirstOrDefault(o => o.Minutes == RefreshMinutes) ?? RefreshOptions[3];
        set
        {
            if (value is not null && RefreshMinutes != value.Minutes)
            {
                RefreshMinutes = value.Minutes;
                OnPropertyChanged();
            }
        }
    }

    partial void OnRefreshMinutesChanged(int value)
    {
        _settings.RefreshMinutes = value;
        _pulseOrchestrator.UpdateRefreshInterval(TimeSpan.FromMinutes(value));
        SaveSettingsInBackground();
        OnPropertyChanged(nameof(SelectedRefreshOption));
    }

    partial void OnStartAtLoginChanged(bool value)
    {
        _settings.StartAtLogin = value;
        SetStartupRegistryValue(value);
        SaveSettingsInBackground();
    }

    partial void OnHotkeyEnabledChanged(bool value)
    {
        if (_suppressHotkeyChange)
        {
            return;
        }

        var result = _hotkeyService.Apply(value, Hotkey);
        if (!result.IsSuccess)
        {
            HotkeyStatus = result.Error;
            _suppressHotkeyChange = true;
            HotkeyEnabled = _settings.HotkeyEnabled;
            _suppressHotkeyChange = false;
            return;
        }

        _settings.HotkeyEnabled = value;
        HotkeyStatus = value ? $"Active: {result.NormalizedHotkey}" : "Global shortcut is off.";
        SaveSettingsInBackground();
    }

    partial void OnHotkeyChanged(string value)
    {
        if (_suppressHotkeyChange)
        {
            return;
        }

        if (!HotkeyEnabled)
        {
            _settings.Hotkey = value.Trim();
            HotkeyStatus = "Shortcut will be validated when enabled.";
            SaveSettingsInBackground();
            return;
        }

        var result = _hotkeyService.Apply(true, value);
        if (!result.IsSuccess)
        {
            HotkeyStatus = result.Error;
            _suppressHotkeyChange = true;
            Hotkey = _settings.Hotkey;
            _suppressHotkeyChange = false;
            return;
        }

        _settings.Hotkey = result.NormalizedHotkey;
        if (!string.Equals(Hotkey, result.NormalizedHotkey, StringComparison.Ordinal))
        {
            _suppressHotkeyChange = true;
            Hotkey = result.NormalizedHotkey;
            _suppressHotkeyChange = false;
        }
        HotkeyStatus = $"Active: {result.NormalizedHotkey}";
        SaveSettingsInBackground();
    }

    partial void OnAutomaticUpdateChecksEnabledChanged(bool value)
    {
        _settings.AutomaticUpdateChecksEnabled = value;
        SaveSettingsInBackground();
    }

    partial void OnDebugLoggingEnabledChanged(bool value)
    {
        if (_suppressDebugLoggingChange || _debugLogging is null)
        {
            return;
        }

        // The controller saves the setting itself and raises StateChanged,
        // which brings the checkbox back in line if turning on failed.
        _ = ApplyDebugLoggingAsync(value);
    }

    private async Task ApplyDebugLoggingAsync(bool enabled)
    {
        try
        {
            await _debugLogging!.SetEnabledAsync(enabled).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Changing debug logging failed");
        }

        SyncDebugLoggingFromController();
    }

    private void SyncDebugLoggingFromController()
    {
        if (_debugLogging is null)
        {
            return;
        }

        _suppressDebugLoggingChange = true;
        try
        {
            DebugLoggingEnabled = _debugLogging.IsEnabled;
        }
        finally
        {
            _suppressDebugLoggingChange = false;
        }

        OnPropertyChanged(nameof(DebugLoggingStatus));
    }

    private bool CanOpenDebugLogFolder() => DebugLoggingEnabled;

    [RelayCommand(CanExecute = nameof(CanOpenDebugLogFolder))]
    private void OpenDebugLogFolder()
    {
        if (_debugLogging is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(_debugLogging.Directory);
            Process.Start(new ProcessStartInfo
            {
                // Absolute path: a bare "explorer.exe" could be resolved from
                // an attacker-writable directory.
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                WorkingDirectory = SystemExecutables.TrustedWorkingDirectory,
                ArgumentList = { _debugLogging.Directory },
                UseShellExecute = false
            });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not open the debug log folder");
        }
    }

    public void RefreshAccountRows() => RebuildProviderRows();

    private void RebuildSessionAutoStartGroups()
    {
        SessionAutoStartGroups.Clear();
        var accounts = (_settings.Accounts ?? []).Where(account => account.IsValid).ToList();
        SessionAutoStartGroups.Add(SessionAutoStartGroupViewModel.Create(
            "Automatically start new Claude 5-hour windows",
            "After an observed window expires, starts the next one with a minimal Claude Code prompt.",
            accounts.Where(account => account.IsClaude).ToList(),
            SaveSettingsInBackground));
        SessionAutoStartGroups.Add(SessionAutoStartGroupViewModel.Create(
            "Automatically start new Codex 5-hour windows",
            "When an account is idle, starts a window with an isolated read-only Codex prompt, then starts the next one after expiry.",
            accounts.Where(account => account.IsCodex).ToList(),
            SaveSettingsInBackground));
    }

    private void RebuildProviderRows()
    {
        RebuildSessionAutoStartGroups();
        ProviderRows.Clear();
        var rows = new List<ProviderRowViewModel>();
        foreach (var account in (_settings.Accounts ?? []).Where(a => a.IsValid))
        {
            var kind = account.IsClaude ? MonitoredAccountSettings.ClaudeType : MonitoredAccountSettings.CodexType;
            var providerId = $"{kind}:{account.Id}";
            rows.Add(new ProviderRowViewModel(
                kind,
                account.Id,
                MonitoredAccountSettings.NormalizeDisplayName(account.DisplayName, account.Id),
                account.ConfigDir,
                IsPrimaryProvider(providerId),
                _settings.IsFloatingPanelProviderVisible(providerId),
                UsageAlertsEnabled: _settings.IsUsageAlertProviderEnabled(providerId),
                UsageAlertThreshold: _settings.GetUsageAlertThreshold(providerId)));
        }

        if (_settings.HasZaiKey)
        {
            rows.Add(new ProviderRowViewModel(
                "zai",
                null,
                _settings.ZAiDisplayName,
                "API key configured",
                IsPrimaryProvider("zai"),
                _settings.IsFloatingPanelProviderVisible("zai"),
                UsageAlertsEnabled: _settings.IsUsageAlertProviderEnabled("zai"),
                UsageAlertThreshold: _settings.GetUsageAlertThreshold("zai")));
        }

        if (_settings.CopilotEnabled)
        {
            rows.Add(new ProviderRowViewModel(
                "copilot",
                null,
                "Copilot",
                "Token in Windows Credential Manager",
                IsPrimaryProvider("copilot"),
                _settings.IsFloatingPanelProviderVisible("copilot"),
                UsageAlertsEnabled: _settings.IsUsageAlertProviderEnabled("copilot"),
                UsageAlertThreshold: _settings.GetUsageAlertThreshold("copilot")));
        }

        if (_settings.AntigravityEnabled)
        {
            rows.Add(new ProviderRowViewModel(
                AntigravityKind,
                null,
                "Antigravity",
                $"agy, checked at most every {_settings.AntigravityMinIntervalMinutes} min",
                IsPrimaryProvider(AntigravityKind),
                _settings.IsFloatingPanelProviderVisible(AntigravityKind),
                UsageAlertsEnabled: _settings.IsUsageAlertProviderEnabled(AntigravityKind),
                UsageAlertThreshold: _settings.GetUsageAlertThreshold(AntigravityKind)));
        }

        foreach (var organization in _settings.GetSupportedApiOrganizations())
        {
            rows.Add(new ProviderRowViewModel(
                ApiOrganizationSettings.OpenAiType,
                organization.Id,
                MonitoredAccountSettings.NormalizeDisplayName(organization.DisplayName, ApiOrganizationSettings.OpenAiDefaultName),
                organization.MonthlyBudgetUsd is { } budget
                    ? $"Monthly budget {SpendText.Amount(budget)}"
                    : "No monthly budget",
                IsPrimaryProvider(organization.ProviderId),
                _settings.IsFloatingPanelProviderVisible(organization.ProviderId),
                UsageAlertsEnabled: _settings.IsUsageAlertProviderEnabled(organization.ProviderId),
                UsageAlertThreshold: _settings.GetUsageAlertThreshold(organization.ProviderId),
                HasUsageAlerts: _settings.HasUsageAlerts(organization.ProviderId)));
        }

        if (_settings.EnsureFloatingPanelHasVisibleProvider(rows.Select(row => row.ProviderId)))
        {
            rows = rows.Select(row => row with { IsShownInFloatingPanel = true }).ToList();
            SaveSettingsInBackground();
        }

        var selectedCount = rows.Count(row => row.IsShownInFloatingPanel);
        var remoteViewCount = rows.Count(row => _settings.IsShownInRemoteView(row.ProviderId));
        foreach (var row in rows)
        {
            var isShownInRemoteView = _settings.IsShownInRemoteView(row.ProviderId);
            ProviderRows.Add(row with
            {
                CanChangeFloatingPanelSelection = !row.IsShownInFloatingPanel || selectedCount > 1,
                IsShownInRemoteView = isShownInRemoteView,
                CanChangeRemoteViewSelection = !isShownInRemoteView || remoteViewCount > 1
            });
        }
    }

    private bool IsPrimaryProvider(string providerId) =>
        string.Equals(_settings.PrimaryAccountId, providerId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Toggles the primary account: the tray icon shows this account's status
    /// and it is pinned to the top of the widget overview.
    /// </summary>
    [RelayCommand]
    private void SetPrimaryRow(ProviderRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        _settings.PrimaryAccountId = row.IsPrimary ? null : row.ProviderId;
        SaveSettingsInBackground();
        RebuildProviderRows();
        AccountsRestartMessage = row.IsPrimary ? "Primary account cleared." : $"{row.Name} set as primary.";
        _pulseOrchestrator.RepublishLastState();
    }

    [RelayCommand]
    private void ToggleFloatingPanelAccount(ProviderRowViewModel? row)
    {
        if (row is null || !row.CanChangeFloatingPanelSelection)
        {
            return;
        }

        _settings.SetFloatingPanelProviderVisible(row.ProviderId, !row.IsShownInFloatingPanel);
        SaveSettingsInBackground();
        RebuildProviderRows();
        _pulseOrchestrator.RepublishLastState();
    }

    [RelayCommand]
    private void ToggleRemoteViewAccount(ProviderRowViewModel? row)
    {
        if (row is null || !row.CanChangeRemoteViewSelection)
        {
            return;
        }

        _settings.SetShownInRemoteView(row.ProviderId, !row.IsShownInRemoteView);
        SaveSettingsInBackground();
        RebuildProviderRows();
        _remoteViewUploader?.PublishAfterAccountChange();
    }

    [RelayCommand]
    private void ToggleUsageAlertAccount(ProviderRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        _settings.SetUsageAlertRule(
            row.ProviderId,
            !row.UsageAlertsEnabled,
            row.UsageAlertThreshold);
        SaveSettingsInBackground();
        RebuildProviderRows();
        _pulseOrchestrator.RepublishLastState();
    }

    [RelayCommand]
    private void TestNotification()
    {
        TestNotificationRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task ReloginProviderRowAsync(ProviderRowViewModel? row)
    {
        if (row is not { CanRelogin: true } || string.IsNullOrWhiteSpace(row.Detail))
        {
            return;
        }

        // Another person may sign in to this folder. Until the sign-in is over,
        // nothing is stored (a refresh meanwhile may still read the previous
        // person), and the stored usage is removed from disk before the window
        // opens, so even a crash during the sign-in cannot show it again.
        using var storingPaused = _startupCache?.Suspend();
        if (_startupCache is not null &&
            !await _startupCache.ClearAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true))
        {
            AccountsRestartMessage = $"Could not prepare {row.Name} sign-in because saved usage could not be removed. Try again.";
            return;
        }

        var command = row.IsCodex
            ? CodexSignInCommand.Create(row.Detail, "Complete Codex sign-in. This window closes by itself when it is done.")
            : $"$env:CLAUDE_CONFIG_DIR={PowerShellLiteral.Quote(row.Detail)}; Write-Host 'If needed, type /login in Claude Code, then /exit to finish.' -ForegroundColor Cyan; claude";

        if (!TryOpenPowerShell(command, out var process) || process is null)
        {
            AccountsRestartMessage = $"Could not open PowerShell for {row.Name}.";
            return;
        }

        AccountsRestartMessage = $"Complete {row.Name} sign-in in the PowerShell window.";
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(true);
            // Another account may now be signed in under the same folder: drop
            // refreshes that started during the sign-in, then store again.
            _startupCache?.Clear();
            storingPaused?.Dispose();
            _accountSources?.Reload();
            await RefreshAndPublishAsync();
            AccountsRestartMessage = $"{row.Name} relogin finished. Usage refreshed.";
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Provider relogin refresh failed for {ProviderId}", row.ProviderId);
            AccountsRestartMessage = $"{row.Name} relogin finished, but usage could not refresh.";
        }
        finally
        {
            process.Dispose();
        }
    }

    public void SetUsageAlertThreshold(ProviderRowViewModel row, string? text)
    {
        ArgumentNullException.ThrowIfNull(row);

        var threshold = int.TryParse(text, out var parsed)
            ? Math.Clamp(parsed, 1, 100)
            : row.UsageAlertThreshold;
        _settings.SetUsageAlertRule(row.ProviderId, row.UsageAlertsEnabled, threshold);
        SaveSettingsInBackground();
        RebuildProviderRows();
        _pulseOrchestrator.RepublishLastState();
    }

    private void ApplyAccountsChanged(string message = "Saved and applied.")
    {
        _startupCache?.Clear();
        AccountsRestartMessage = message;
        SaveSettingsInBackground();
        _accountSources?.Reload();
        _analytics.Invalidate();
        RebuildProviderRows();
        OnPropertyChanged(nameof(RemoteViewHint));
        _remoteViewUploader?.PublishAfterAccountChange();
        _ = RefreshAndPublishAsync();
    }

    private async Task RefreshAndPublishAsync()
    {
        _remoteViewUploader?.HoldUnpublishedAccountsUntilRefreshed();
        try
        {
            await _pulseOrchestrator.RefreshOnceAsync(RefreshTrigger.Silent, CancellationToken.None);
        }
        finally
        {
            _remoteViewUploader?.ReleaseRefreshedAccounts();
            _remoteViewUploader?.PublishAfterAccountChange();
        }
    }

    /// <summary>Adds a Claude/Codex account from the Add-account dialog.</summary>
    public void AddAccountFromDialog(string type, string displayName, string configDir)
    {
        _settings.Accounts ??= [];
        _settings.Accounts.Add(new MonitoredAccountSettings
        {
            Id = NextAccountId(type),
            Type = type,
            DisplayName = MonitoredAccountSettings.NormalizeDisplayName(displayName, type),
            ConfigDir = configDir
        });
        ApplyAccountsChanged();
    }

    /// <summary>Updates an existing Claude/Codex account from the Edit dialog.</summary>
    public void UpdateAccountFromDialog(string accountId, string displayName, string configDir)
    {
        var account = (_settings.Accounts ?? []).FirstOrDefault(a =>
            string.Equals(a.Id, accountId, StringComparison.OrdinalIgnoreCase));
        if (account is null)
        {
            return;
        }

        account.DisplayName = MonitoredAccountSettings.NormalizeDisplayName(displayName, account.Id);
        account.ConfigDir = configDir;
        ApplyAccountsChanged();
    }

    /// <summary>Stores the Z.AI key + display name. An empty key keeps the existing one (edit mode).</summary>
    public void ConfigureZai(string displayName, string apiKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            _settings.ZAiCodingApiKey = apiKey;
            OnPropertyChanged(nameof(CanAutoStartZaiFiveHourWindow));
        }
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            _settings.ZAiDisplayName = displayName.Trim();
        }

        ApplyAccountsChanged("Z.AI configured.");
    }

    /// <summary>Enables Copilot and stores its token. An empty token keeps the existing one (edit mode).</summary>
    public void ConfigureCopilot(string token)
    {
        _settings.CopilotEnabled = true;
        CopilotEnabled = true;
        if (!string.IsNullOrWhiteSpace(token))
        {
            _ = SaveCopilotTokenAsync(token);
        }

        ApplyAccountsChanged("Copilot configured.");
    }

    private const string AntigravityKind = "antigravity";

    /// <summary>The minimum minutes between two Antigravity checks, for the Edit dialog.</summary>
    public int AntigravityMinIntervalMinutes => _settings.AntigravityMinIntervalMinutes;

    /// <summary>
    /// Enables Antigravity with the given minimum check interval. A null
    /// interval keeps the current one. No secret is involved: agy keeps its
    /// own sign-in.
    /// </summary>
    public void ConfigureAntigravity(int? intervalMinutes)
    {
        _settings.AntigravityEnabled = true;
        if (intervalMinutes is { } minutes)
        {
            _settings.AntigravityMinIntervalMinutes = minutes;
        }

        ApplyAccountsChanged("Antigravity configured.");
    }

    private const string KeyNotStoredMessage =
        "Windows Credential Manager did not store the key. Nothing was changed. Try again.";

    public decimal? ApiOrganizationBudget(string organizationId) =>
        _settings.FindApiOrganization(organizationId)?.MonthlyBudgetUsd;

    public async Task<OpenAiRequestStatus> CheckOpenAiKeyAsync(string key, CancellationToken cancellationToken)
    {
        if (_openAiClient is null)
        {
            return OpenAiRequestStatus.Unavailable;
        }

        var (start, end) = OpenAiSpendSource.MonthOf(DateTimeOffset.UtcNow);
        return (await _openAiClient.ReadTotalAsync(key, start, end, cancellationToken)).Status;
    }

    public async Task AddApiOrganizationAsync(string displayName, decimal? monthlyBudgetUsd, string key)
    {
        if (_apiOrganizations is not null && await _apiOrganizations.AddAsync(displayName, monthlyBudgetUsd, key))
        {
            ApplyAccountsChanged("OpenAI API organization added.");
            return;
        }

        AccountsRestartMessage = KeyNotStoredMessage;
    }

    public async Task UpdateApiOrganizationAsync(
        string organizationId, string displayName, decimal? monthlyBudgetUsd, string newKey)
    {
        if (_apiOrganizations is not null &&
            await _apiOrganizations.UpdateAsync(organizationId, displayName, monthlyBudgetUsd, newKey))
        {
            ApplyAccountsChanged("OpenAI API organization updated.");
            return;
        }

        AccountsRestartMessage = KeyNotStoredMessage;
    }

    private async Task RemoveApiOrganizationAsync(ProviderRowViewModel row)
    {
        if (_apiOrganizations is null || !await _apiOrganizations.RemoveAsync(row.AccountId!))
        {
            AccountsRestartMessage = "Could not confirm that the key was deleted, so the organization was not removed. Try again.";
            return;
        }

        _settings.SetFloatingPanelProviderVisible(row.ProviderId, visible: true);
        _settings.RemoveUsageAlertRule(row.ProviderId);
        if (row.IsPrimary)
        {
            _settings.PrimaryAccountId = null;
        }

        ApplyAccountsChanged("OpenAI API organization removed.");
    }

    private string NextAccountId(string type)
    {
        for (var index = 1; ; index++)
        {
            var candidate = $"{type}-{index}";
            if (_settings.IsShownInRemoteView($"{type}:{candidate}") &&
                !(_settings.Accounts ?? []).Any(a => string.Equals(a.Id, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                return candidate;
            }
        }
    }

    [RelayCommand]
    private void RemoveProviderRow(ProviderRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        if (row.Kind == ApiOrganizationSettings.OpenAiType)
        {
            _ = RemoveApiOrganizationAsync(row);
            return;
        }

        _settings.SetFloatingPanelProviderVisible(row.ProviderId, visible: true);
        _settings.RemoveUsageAlertRule(row.ProviderId);

        switch (row.Kind)
        {
            case "zai":
                AutoStartZaiFiveHourWindow = false;
                _settings.ZAiCodingApiKey = null;
                _settings.ZAiApiKey = null;
                OnPropertyChanged(nameof(CanAutoStartZaiFiveHourWindow));
                ApplyAccountsChanged("Z.AI removed.");
                break;

            case "copilot":
                _settings.CopilotEnabled = false;
                CopilotEnabled = false;
                _ = ClearCopilotTokenAsync();
                ApplyAccountsChanged("Copilot removed.");
                break;

            case AntigravityKind:
                _settings.AntigravityEnabled = false;
                if (string.Equals(_settings.PrimaryAccountId, AntigravityKind, StringComparison.OrdinalIgnoreCase))
                {
                    _settings.PrimaryAccountId = null;
                }
                ApplyAccountsChanged("Antigravity removed.");
                break;

            default:
                _settings.Accounts?.RemoveAll(a =>
                    string.Equals(a.Id, row.AccountId, StringComparison.OrdinalIgnoreCase));
                if (row.IsPrimary)
                {
                    _settings.PrimaryAccountId = null;
                }
                ApplyAccountsChanged("Account removed.");
                break;
        }
    }

    [RelayCommand]
    private void RestartApp()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            return;
        }

        // Relaunch after a short delay so the single-instance mutex is released
        // before the new process tries to acquire it.
        Process.Start(new ProcessStartInfo
        {
            // Absolute System32 path and a pinned working directory so a bare
            // "cmd.exe" cannot be resolved from an attacker-writable directory.
            FileName = SystemExecutables.Cmd,
            WorkingDirectory = SystemExecutables.TrustedWorkingDirectory,
            Arguments = $"/c timeout /t 2 /nobreak >nul & start \"\" \"{exe}\"",
            CreateNoWindow = true,
            UseShellExecute = false
        });
        System.Windows.Application.Current.Shutdown(0);
    }

    private static bool TryOpenPowerShell(string command, out Process? process)
    {
        process = null;
        try
        {
            var startInfo = new ProcessStartInfo
            {
                // Absolute System32 path so a bare image name cannot be
                // hijacked from the current directory or PATH.
                FileName = SystemExecutables.PowerShell,
                UseShellExecute = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            };
            // The window closes by itself after a successful sign-in, which
            // lets the refresh run right away; a failure stays readable.
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add(PowerShellSignInScript.PauseOnFailure(command));
            process = Process.Start(startInfo);
            return process is not null;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not open provider sign-in in PowerShell");
            return false;
        }
    }

    partial void OnShowOverviewResetTimesChanged(bool value)
    {
        _settings.ShowOverviewResetTimes = value;
        SaveSettingsInBackground();
        _pulseOrchestrator.RepublishLastState();
    }

    partial void OnShowRemainingPercentagesChanged(bool value)
    {
        _settings.ShowRemainingPercentages = value;
        SaveSettingsInBackground();
        _pulseOrchestrator.RepublishLastState();
    }

    partial void OnShowWeeklyBeforeSessionChanged(bool value)
    {
        _settings.ShowWeeklyBeforeSession = value;
        SaveSettingsInBackground();
        _pulseOrchestrator.RepublishLastState();
    }

    public void SaveFloatingPanelSize(double width, double height)
    {
        _settings.FloatingPanelWidth = width;
        _settings.FloatingPanelHeight = height;
        SaveSettingsInBackground();
    }

    public void HideFloatingPanel() => ShowFloatingStatusPanel = false;

    partial void OnShowFloatingStatusPanelChanged(bool value)
    {
        _settings.ShowFloatingStatusPanel = value;
        SaveSettingsInBackground();
        _pulseOrchestrator.RepublishLastState();
    }

    partial void OnUsageAlertsEnabledChanged(bool value)
    {
        _settings.UsageAlertsEnabled = value;
        SaveSettingsInBackground();
        _pulseOrchestrator.RepublishLastState();
    }

    partial void OnUsageResetAlertsEnabledChanged(bool value)
    {
        _settings.UsageResetAlertsEnabled = value;
        SaveSettingsInBackground();
        _pulseOrchestrator.RepublishLastState();
    }

    partial void OnFloatingPanelPositionChanged(string value)
    {
        var normalized = FloatingPanelPlacementCalculator.NormalizeSetting(value);
        if (!string.Equals(value, normalized, StringComparison.Ordinal))
        {
            FloatingPanelPosition = normalized;
            return;
        }

        _settings.FloatingPanelPosition = normalized;
        SaveSettingsInBackground();
        _pulseOrchestrator.RepublishLastState();
    }

    partial void OnAutoStartZaiFiveHourWindowChanged(bool value)
    {
        _settings.AutoStartZaiFiveHourWindow = value;
        SaveSettingsInBackground();
    }

    partial void OnSessionActivationScheduleEnabledChanged(bool value)
    {
        _settings.SessionActivationScheduleEnabled = value;
        SaveSettingsInBackground();
        NotifySessionActivationScheduleDescriptionChanged();
    }

    private SessionActivationHourOption FindSessionActivationHour(int hour, int fallbackHour) =>
        SessionActivationHourOptions.FirstOrDefault(option => option.Hour == hour) ??
        SessionActivationHourOptions[fallbackHour];

    private void NotifySessionActivationScheduleDescriptionChanged()
    {
        OnPropertyChanged(nameof(SessionActivationScheduleDescription));
        OnPropertyChanged(nameof(HasInvalidSessionActivationSchedule));
    }

    /// <summary>
    /// Applies a change that can move the usage sharing target together with
    /// the removal of the old target it causes, under the lock settings saves
    /// serialize with, so no save ever holds one without the other.
    /// </summary>
    private Task<bool>? ChangeSharingTarget(Action change)
    {
        lock (_settings.SyncRoot)
        {
            change();
            return _remoteViewUploader?.Sharing.Reconcile();
        }
    }

    partial void OnRemoteViewEnabledChanged(bool value)
    {
        RemoteViewQrImage = null;

        // A shared usage report leaves with the remote view; its removal is
        // queued first and saved with this change.
        _ = ChangeSharingTarget(() =>
        {
            _settings.RemoteViewEnabled = value;

            // The write id is minted on first enable and then kept, so the link
            // a user has already sent to their phone keeps working. Ids from
            // older versions are already 32 lowercase hex characters.
            if (value && !RemoteViewIds.IsValidId(_settings.RemoteViewId))
            {
                _settings.RemoteViewId = RemoteViewIds.MintWriteId();
            }
        });

        RemoteViewMessage = DescribeRemoteViewUrlProblems();

        if (!value)
        {
            // Turning it off stops uploads; the stored snapshot is removed too,
            // instead of sitting on the server until the weekly expiry. The
            // write id is kept so re-enabling restores the same link.
            _ = ReportRemoteSnapshotDeleteAsync(_settings.RemoteViewId);
        }

        SaveSettingsInBackground();
        OnPropertyChanged(nameof(ShareLink));
        OnPropertyChanged(nameof(RemoteViewHint));
        _pulseOrchestrator.RepublishLastState();
    }

    partial void OnRemoteViewShareUsageChanged(bool value)
    {
        // Queues the removal of the shared report when sharing stops, and
        // records it in settings together with the flag.
        var removal = ChangeSharingTarget(() => _settings.RemoteViewShareUsage = value);
        SaveSettingsInBackground();

        if (!value && removal is not null)
        {
            _ = ReportRemoteUsageDeleteAsync(removal);
        }
        else if (value)
        {
            RemoteViewMessage = DescribeRemoteViewUrlProblems();
        }

        // The snapshot announces sharing, so the viewer learns at once.
        _remoteViewUploader?.RequestImmediateUpload();
        _pulseOrchestrator.RepublishLastState();
    }

    /// <summary>Says truthfully whether the shared usage report is gone.</summary>
    private async Task ReportRemoteUsageDeleteAsync(Task<bool> removal)
    {
        bool removed;
        try
        {
            removed = await removal.ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Warning("Remote usage removal failed: {ErrorKind}", ex.GetType().Name);
            removed = false;
        }

        // Sharing may have been turned back on meanwhile.
        if (_settings.RemoteViewShareUsage && _settings.RemoteViewEnabled)
        {
            return;
        }

        RemoteViewMessage = removed ? RemoteUsageSharing.RemovedStatus : RemoteUsageSharing.RemovalPendingStatus;
    }

    partial void OnRemoteViewUploadUrlChanged(string value)
    {
        // Usage shared to the previous relay is removed from there.
        _ = ChangeSharingTarget(() => _settings.RemoteViewUploadUrl = string.IsNullOrWhiteSpace(value) ? null : value.Trim());
        RemoteViewMessage = DescribeRemoteViewUrlProblems();
        SaveSettingsInBackground();

        // The hint names the endpoint in use, which this box just changed.
        OnPropertyChanged(nameof(RemoteViewHint));
    }

    partial void OnRemoteViewPageUrlChanged(string value)
    {
        RemoteViewQrImage = null;
        _settings.RemoteViewPageUrl = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        RemoteViewMessage = DescribeRemoteViewUrlProblems();
        SaveSettingsInBackground();
        OnPropertyChanged(nameof(ShareLink));
    }

    /// <summary>
    /// Names any endpoint override that was rejected, read off the effective
    /// endpoints so the notice cannot disagree with what the app actually does.
    /// A rejected override switches the feature off instead of falling back to
    /// the built-in service, because the snapshot and the write id travel over
    /// this URL.
    /// </summary>
    private string DescribeRemoteViewUrlProblems()
    {
        var badUpload = !string.IsNullOrWhiteSpace(_settings.RemoteViewUploadUrl) &&
                        _settings.EffectiveRemoteViewUploadUrl is null;
        var badPage = !string.IsNullOrWhiteSpace(_settings.RemoteViewPageUrl) &&
                      _settings.EffectiveRemoteViewPageUrl is null;

        return (badUpload, badPage) switch
        {
            (true, true) => "Both URLs must start with https. Nothing is uploaded and there is no share link until you fix them.",
            (true, false) => "Upload endpoint must start with https. Nothing is uploaded until you fix it.",
            (false, true) => "Viewer page must start with https. There is no share link until you fix it.",
            _ => string.Empty
        };
    }

    /// <summary>
    /// Mints a fresh write id, so the previous share link can no longer be used
    /// to read this machine's usage. Deliberately confirm-free: the hint next to
    /// the button says what it costs.
    /// </summary>
    [RelayCommand]
    private void NewRemoteViewLink()
    {
        RemoteViewQrImage = null;
        var retiredWriteId = _settings.RemoteViewId;
        // Usage shared under the old link is removed, ahead of its snapshot.
        _ = ChangeSharingTarget(() => _settings.RemoteViewId = RemoteViewIds.MintWriteId());
        SaveSettingsInBackground();
        OnPropertyChanged(nameof(ShareLink));
        RemoteViewMessage = "New link ready. The old one no longer updates.";

        // Best effort: the old snapshot would expire on its own within a week.
        _ = _remoteViewUploader?.DeleteAsync(retiredWriteId);

        if (_settings.RemoteViewEnabled)
        {
            // Skip the upload throttle so the link a user copies right now works.
            _remoteViewUploader?.RequestImmediateUpload();
            _pulseOrchestrator.RepublishLastState();
        }
    }

    public void RefreshUsageCacheInfo()
    {
        UsageCacheSummary = FormatCacheInfo(_analytics.GetCacheInfo());
        UsageHistorySummary = FormatHistoryInfo(_analytics.GetHistoryInfo());
    }

    public static IReadOnlyList<RetentionOption> HistoryRetentionOptions { get; } =
        AppSettings.UsageHistoryRetentionChoices
            .Select(days => new RetentionOption(days, days switch
            {
                0 => "Forever",
                365 => "1 year",
                _ => $"{days / 365} years"
            }))
            .ToArray();

    public RetentionOption SelectedHistoryRetentionOption
    {
        get => HistoryRetentionOptions.FirstOrDefault(option => option.Days == _settings.UsageHistoryRetentionDays)
            ?? HistoryRetentionOptions.First(option => option.Days == AppSettings.DefaultUsageHistoryRetentionDays);
        set
        {
            if (value is null || value.Days == _settings.UsageHistoryRetentionDays)
            {
                return;
            }

            _settings.UsageHistoryRetentionDays = value.Days;
            SaveSettingsInBackground();
            // Reports hide expired usage right away; the files follow on the
            // next sync. Off the UI thread: a running sync holds the scan lock.
            _ = Task.Run(_analytics.Invalidate);
            OnPropertyChanged();
        }
    }

    [ObservableProperty]
    private string usageHistorySummary = string.Empty;

    /// <summary>True while the inline "delete history?" confirmation is shown.</summary>
    [ObservableProperty]
    private bool isHistoryDeleteConfirmationVisible;

    [ObservableProperty]
    private bool isDeletingHistory;

    [RelayCommand]
    private void RequestDeleteHistory() => IsHistoryDeleteConfirmationVisible = true;

    [RelayCommand]
    private void CancelDeleteHistory() => IsHistoryDeleteConfirmationVisible = false;

    [RelayCommand]
    private async Task ConfirmDeleteHistoryAsync()
    {
        if (IsDeletingHistory)
        {
            return;
        }

        IsHistoryDeleteConfirmationVisible = false;
        IsDeletingHistory = true;
        UsageHistorySummary = "Deleting usage history...";
        try
        {
            var deleted = await Task.Run(() => _analytics.DeleteHistoryAsync(CancellationToken.None)).ConfigureAwait(true);
            UsageHistorySummary = deleted
                ? "Usage history deleted. Usage from now on will be saved again."
                : "Usage history could not be fully deleted right now. Try again in a moment.";
        }
        catch (Exception ex)
        {
            Log.Warning(
                "Could not delete usage history: {ErrorKind}: {Error}",
                ex.GetType().Name,
                LogRedaction.Redact(ex.Message));
            UsageHistorySummary = "Could not delete the usage history. Try again in a moment.";
        }
        finally
        {
            IsDeletingHistory = false;
        }
    }

    private static string FormatHistoryInfo(UsageHistoryInfo info)
    {
        if (info.FirstBucket is not { } first)
        {
            return "No usage history saved yet. It is saved in the background a minute after the app starts, then every 6 hours.";
        }

        var since = first.ToLocalTime().ToString("d MMM yyyy", CultureInfo.InvariantCulture);
        return $"Saved usage from {since}, {FormatBytes(info.Bytes)}.";
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024L * 1024L => $"{bytes / (1024d * 1024d):0.##} MB",
        >= 1024L => $"{bytes / 1024d:0.##} KB",
        _ => $"{bytes} bytes"
    };

    [RelayCommand]
    private async Task ClearUsageCacheAsync()
    {
        if (IsClearingUsageCache)
        {
            return;
        }

        IsClearingUsageCache = true;
        UsageCacheSummary = "Clearing local usage cache...";
        try
        {
            var info = await Task.Run(() => _analytics.ClearCacheAsync(CancellationToken.None)).ConfigureAwait(true);
            UsageCacheSummary = info.FileCount == 0
                ? "Usage cache cleared. The next usage report will perform a full scan."
                : FormatCacheInfo(info);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not clear usage cache");
            UsageCacheSummary = "Could not clear the usage cache.";
        }
        finally
        {
            IsClearingUsageCache = false;
        }
    }

    private static string FormatCacheInfo(UsageCacheInfo info) =>
        $"{info.FileCount:N0} cached files, {FormatBytes(info.Bytes)}.";

    /// <summary>Deletes the remote snapshot and reports the outcome truthfully.</summary>
    private async Task ReportRemoteSnapshotDeleteAsync(string? writeId)
    {
        if (_remoteViewUploader is null || !RemoteViewIds.IsValidId(writeId))
        {
            return;
        }

        var deleted = await _remoteViewUploader.DeleteAsync(writeId).ConfigureAwait(true);

        // The user may have toggled it back on while the request was in flight.
        if (_settings.RemoteViewEnabled)
        {
            return;
        }

        RemoteViewMessage = deleted
            ? "Uploads stopped and the shared snapshot was removed."
            : "Uploads stopped. The shared snapshot expires within a week.";
    }

    [RelayCommand]
    private void CopyShareLink()
    {
        var link = ShareLink;
        if (string.IsNullOrEmpty(link))
        {
            return;
        }

        try
        {
            System.Windows.Clipboard.SetText(link);
        }
        catch (Exception ex)
        {
            // The clipboard can be locked by another process; nothing to recover.
            Debug.WriteLine($"Share link copy failed: {ex.Message}");
        }
    }

    [RelayCommand]
    private void GenerateRemoteViewQrCode()
    {
        var qr = RemoteViewQrCode.Create(_settings);
        if (qr is null)
        {
            RemoteViewQrImage = null;
            RemoteViewMessage = "Enable remote view and finish the viewer URL before generating a QR code.";
            return;
        }

        using var stream = new MemoryStream(qr.PngBytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        RemoteViewQrImage = image;
    }

    partial void OnCopilotEnabledChanged(bool value)
    {
        _settings.CopilotEnabled = value;
        SaveSettingsInBackground();
        _ = _pulseOrchestrator.RefreshOnceAsync(RefreshTrigger.Silent, CancellationToken.None);
    }

    public async Task SaveCopilotTokenAsync(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            CopilotTokenStatus = "Copilot token is required.";
            return;
        }

        IsCopilotTokenBusy = true;
        try
        {
            var trimmedToken = token.Trim();
            await _credentialVault.SaveAsync(CredentialKeys.CopilotToken, trimmedToken, CancellationToken.None);
            var validation = await _copilotFetcher.FetchAsync(trimmedToken, CancellationToken.None);
            HasCopilotToken = true;
            CopilotTokenStatus = validation.Status == CopilotFetchStatus.Success
                ? "Copilot token saved."
                : validation.StatusSummary;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Copilot token save failed: {ex.Message}");
            CopilotTokenStatus = "Could not save Copilot token.";
        }
        finally
        {
            IsCopilotTokenBusy = false;
        }
    }

    [RelayCommand]
    private async Task ClearCopilotTokenAsync()
    {
        IsCopilotTokenBusy = true;
        try
        {
            await _credentialVault.DeleteAsync(CredentialKeys.CopilotToken, CancellationToken.None);
            HasCopilotToken = false;
            CopilotTokenStatus = "Copilot token cleared.";
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Copilot token clear failed: {ex.Message}");
            CopilotTokenStatus = "Could not clear Copilot token.";
        }
        finally
        {
            IsCopilotTokenBusy = false;
        }
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (_updateCoordinator is null)
        {
            UpdateStatusText = "Updates are not available.";
            return;
        }

        // Cancel any previous in-flight check before starting a new one
        _updateCheckCts?.Cancel();
        _updateCheckCts?.Dispose();
        _updateCheckCts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = _updateCheckCts.Token;

        IsCheckingForUpdates = true;
        IsUpdateProgressVisible = true;
        IsUpdateProgressIndeterminate = true;
        UpdateProgressPercent = 0;
        UpdateStatusText = "Checking for updates...";
        var promptForAvailableUpdate = false;

        try
        {
            Log.Debug("Manual update check started");
            var result = await _updateCoordinator.CheckForUpdateAsync(ct, forceCheck: true);
            Log.Debug(
                "Manual update check finished: {Status}, version {Version}",
                result.Status,
                result.Update?.Version);
            ApplyUpdateCheckResult(result);
            promptForAvailableUpdate = result.Status == UpdateCheckStatus.UpdateAvailable &&
                result.Update is not null;
        }
        catch (OperationCanceledException)
        {
            UpdateStatusText = "Update check timed out. Try again.";
        }
        catch
        {
            UpdateStatusText = "Could not check for updates.";
        }
        finally
        {
            IsCheckingForUpdates = false;
            IsUpdateProgressVisible = false;
            IsUpdateProgressIndeterminate = false;
        }

        if (promptForAvailableUpdate)
        {
            ManualUpdateAvailable?.Invoke(this, EventArgs.Empty);
        }
    }

    [RelayCommand]
    private async Task InstallUpdateAsync()
    {
        if (_updateCoordinator is null || _availableUpdate is null || IsUpdateBusy)
        {
            return;
        }

        if (UpdatesManagedByWinget)
        {
            UpdateStatusText = $"Run {WingetUpgradeCommand} to update.";
            return;
        }

        _updateCheckCts?.Cancel();
        _updateCheckCts?.Dispose();
        _updateCheckCts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = _updateCheckCts.Token;

        IsInstallingUpdate = true;
        IsUpdateProgressVisible = true;
        IsUpdateProgressIndeterminate = false;
        UpdateProgressPercent = 0;
        UpdateStatusText = "Starting download...";

        try
        {
            var progress = new Progress<UpdateProgress>(ApplyUpdateProgress);
            if (!await _updateCoordinator.DownloadAndStageUpdateAsync(_availableUpdate, progress, ct))
            {
                UpdateStatusText = "Could not prepare the update. Try again.";
                IsUpdateProgressVisible = false;
                return;
            }

            UpdateProgressPercent = 100;
            IsUpdateProgressIndeterminate = true;
            UpdateStatusText = "Installing update. AI Usage Tray will restart automatically...";

            // Let WPF render the final status before the updater asks this process to exit.
            await Task.Delay(750, ct);
            if (await _updateCoordinator.TryApplyPendingUpdateAsync(ct, manualTrigger: true))
            {
                _ = System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
                    System.Windows.Application.Current.Shutdown(0));
                return;
            }

            UpdateStatusText = "Update is ready. Restart the app to install it.";
            IsUpdateProgressVisible = false;
        }
        catch (OperationCanceledException)
        {
            UpdateStatusText = "Update was interrupted. Try again.";
            IsUpdateProgressVisible = false;
        }
        catch
        {
            UpdateStatusText = "Could not install the update. Try again.";
            IsUpdateProgressVisible = false;
        }
        finally
        {
            IsInstallingUpdate = false;
            IsUpdateProgressIndeterminate = false;
        }
    }

    public void ApplyBackgroundUpdateResult(UpdateCheckResult result)
    {
        if (!IsUpdateBusy)
        {
            ApplyUpdateCheckResult(result, background: true);
        }
    }

    public void RefreshUpdateAvailability()
    {
        if (_updateCoordinator?.LastCheckResult is { } result)
        {
            ApplyUpdateCheckResult(result, background: true);
        }
    }

    private void ApplyUpdateCheckResult(UpdateCheckResult result, bool background = false)
    {
        switch (result.Status)
        {
            case UpdateCheckStatus.UpdateAvailable when result.Update is not null:
                _availableUpdate = result.Update;
                AvailableUpdateVersion = result.Update.Version;
                AvailableUpdateNotes = result.Update.ReleaseNotes;
                HasAvailableUpdate = true;
                UpdateStatusText = $"Version {result.Update.Version} is available.";
                break;

            case UpdateCheckStatus.UpToDate:
                ClearAvailableUpdate();
                UpdateStatusText = "You're up to date.";
                break;

            case UpdateCheckStatus.Skipped:
                if (!background)
                {
                    UpdateStatusText = "You're up to date.";
                }
                break;

            case UpdateCheckStatus.Disabled:
                ClearAvailableUpdate();
                UpdateStatusText = "Updates are not available.";
                break;

            case UpdateCheckStatus.AlreadyRunning:
                if (!background)
                {
                    UpdateStatusText = "Update check already in progress.";
                }
                break;

            case UpdateCheckStatus.CheckFailed:
                if (!background)
                {
                    UpdateStatusText = "Could not check for updates.";
                }
                break;
        }
    }

    private void ApplyUpdateProgress(UpdateProgress progress)
    {
        switch (progress.Stage)
        {
            case UpdateProgressStage.Downloading:
                IsUpdateProgressIndeterminate = !progress.Percentage.HasValue;
                if (progress.Percentage is { } percentage)
                {
                    UpdateProgressPercent = percentage;
                    UpdateStatusText = $"Downloading update... {percentage}%";
                }
                else
                {
                    UpdateStatusText = "Downloading update...";
                }
                break;

            case UpdateProgressStage.Verifying:
                IsUpdateProgressIndeterminate = true;
                UpdateStatusText = "Verifying download...";
                break;

            case UpdateProgressStage.Preparing:
                IsUpdateProgressIndeterminate = true;
                UpdateStatusText = "Preparing update...";
                break;

            case UpdateProgressStage.ReadyToInstall:
                IsUpdateProgressIndeterminate = true;
                UpdateProgressPercent = 100;
                UpdateStatusText = "Download complete. Preparing to restart...";
                break;
        }
    }

    private void ClearAvailableUpdate()
    {
        _availableUpdate = null;
        AvailableUpdateVersion = string.Empty;
        AvailableUpdateNotes = string.Empty;
        HasAvailableUpdate = false;
    }

    private CancellationTokenSource? _updateCheckCts;

    /// <summary>Short result line under the export and import actions.</summary>
    [ObservableProperty]
    private string settingsTransferMessage = string.Empty;

    [ObservableProperty]
    private bool isSettingsTransferBusy;

    /// <summary>True while a validated file waits for the user to confirm the import.</summary>
    [ObservableProperty]
    private bool isImportConfirmationVisible;

    [ObservableProperty]
    private string importConfirmationText = string.Empty;

    /// <summary>
    /// Writes the transferable settings to <paramref name="path"/>. Secrets and
    /// this machine's remote-view write id are never part of the file.
    /// </summary>
    public async Task ExportSettingsAsync(string path)
    {
        if (IsSettingsTransferBusy)
        {
            return;
        }

        IsSettingsTransferBusy = true;
        CancelImport();
        try
        {
            // The checkbox mirrors the Run key, which can drift from the saved value.
            _settings.StartAtLogin = StartAtLogin;
            var json = SettingsTransfer.Export(
                _settings,
                Version,
                DateTimeOffset.Now,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            await File.WriteAllTextAsync(path, json, CancellationToken.None).ConfigureAwait(true);
            SettingsTransferMessage = "Settings exported. Copy the file to the other computer and choose Import settings there.";
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Settings export failed");
            SettingsTransferMessage = "Could not save the file. Choose another folder and try again.";
        }
        finally
        {
            IsSettingsTransferBusy = false;
        }
    }

    /// <summary>
    /// Reads and validates an export file, then asks for confirmation. Nothing
    /// changes until <see cref="ConfirmImportCommand"/> runs.
    /// </summary>
    public async Task PrepareImportAsync(string path)
    {
        if (IsSettingsTransferBusy)
        {
            return;
        }

        IsSettingsTransferBusy = true;
        CancelImport();
        try
        {
            string json;
            try
            {
                json = await File.ReadAllTextAsync(path, CancellationToken.None).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "Settings import file could not be read");
                SettingsTransferMessage = "Could not read the file. Check that it is not open in another app and try again.";
                return;
            }

            var parsed = SettingsTransfer.Parse(json);
            if (!parsed.IsSuccess)
            {
                SettingsTransferMessage = parsed.Error switch
                {
                    SettingsImportError.NewerSchema =>
                        "This file comes from a newer version of AI Usage Tray. Update this app, then import again.",
                    SettingsImportError.Damaged =>
                        "This settings file is damaged. Export it again on the other computer.",
                    _ => "This is not an AI Usage Tray settings file. Choose a file made with Export settings."
                };
                return;
            }

            _pendingImport = parsed.File;
            var accountCount = parsed.File!.Settings.Accounts?.Count(account => account.IsValid) ?? 0;
            var from = parsed.File.ExportedAt is { } exportedAt
                ? string.Create(CultureInfo.InvariantCulture, $"Exported {exportedAt.ToLocalTime():d MMM yyyy, HH:mm} with {AccountCountText(accountCount)}. ")
                : $"Contains {AccountCountText(accountCount)}. ";
            ImportConfirmationText = from +
                "Importing replaces your preferences and account list on this computer. API keys, tokens and the remote view link here stay as they are. API organizations on this computer stay.";
            IsImportConfirmationVisible = true;
        }
        finally
        {
            IsSettingsTransferBusy = false;
        }
    }

    [RelayCommand]
    private void CancelImport()
    {
        _pendingImport = null;
        IsImportConfirmationVisible = false;
        ImportConfirmationText = string.Empty;
        SettingsTransferMessage = string.Empty;
    }

    /// <summary>
    /// Applies the confirmed import to the shared settings instance and then
    /// pushes every value through the same handlers a click would run, so
    /// account sources, refresh timer, hotkey, theme, Run key and panels all
    /// update live without a restart.
    /// </summary>
    [RelayCommand]
    private async Task ConfirmImportAsync()
    {
        var import = _pendingImport;
        if (import is null || IsSettingsTransferBusy)
        {
            return;
        }

        IsSettingsTransferBusy = true;
        _pendingImport = null;
        IsImportConfirmationVisible = false;
        ImportConfirmationText = string.Empty;
        SettingsImportResult result;
        _isApplyingImport = true;
        try
        {
            // Held throughout, so a save running meanwhile never captures an
            // imported sharing target without the removal of the old one.
            lock (_settings.SyncRoot)
            {
                result = SettingsTransfer.Apply(
                    _settings,
                    import,
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    Directory.Exists);
                _settings.Accounts = _settings.GetEffectiveAccounts().ToList();
                SyncFromImportedSettings();
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Applying imported settings failed");
            SettingsTransferMessage = "Could not apply the imported settings. Your current settings may be partly changed; check them before closing.";
            IsSettingsTransferBusy = false;
            return;
        }
        finally
        {
            _isApplyingImport = false;
            // The import may have replaced accounts under the same ids.
            _startupCache?.Clear();
        }

        _ = RefreshAndPublishAsync();
        try
        {
            await _settingsStore.SaveAsync(_settings, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Saving imported settings failed");
            SettingsTransferMessage = "Imported settings are active now but could not be saved. Check that %LOCALAPPDATA%\\AIUsageTray is writable, then import again.";
            IsSettingsTransferBusy = false;
            return;
        }

        SettingsTransferMessage = DescribeImportResult(result);
        IsSettingsTransferBusy = false;
    }

    private void SyncFromImportedSettings()
    {
        // Assigning the mirrored properties runs their normal change handlers
        // (refresh timer, Run key, remote view id, republish). A handler only
        // fires when the value differs from what the screen showed, and in that
        // case it writes the same imported value back into _settings.
        RefreshMinutes = _settings.RefreshMinutes;
        StartAtLogin = _settings.StartAtLogin;
        AutomaticUpdateChecksEnabled = _settings.AutomaticUpdateChecksEnabled;
        CopilotEnabled = _settings.CopilotEnabled;
        ShowOverviewResetTimes = _settings.ShowOverviewResetTimes;
        ShowRemainingPercentages = _settings.ShowRemainingPercentages;
        ShowWeeklyBeforeSession = _settings.ShowWeeklyBeforeSession;
        FloatingPanelPosition = _settings.FloatingPanelPosition;
        ShowFloatingStatusPanel = _settings.ShowFloatingStatusPanel;
        UsageAlertsEnabled = _settings.UsageAlertsEnabled;
        UsageResetAlertsEnabled = _settings.UsageResetAlertsEnabled;
        AutoStartZaiFiveHourWindow = _settings.AutoStartZaiFiveHourWindow;
        SessionActivationScheduleEnabled = _settings.SessionActivationScheduleEnabled;
        RemoteViewUploadUrl = _settings.RemoteViewUploadUrl ?? string.Empty;
        RemoteViewPageUrl = _settings.RemoteViewPageUrl ?? string.Empty;
        RemoteViewEnabled = _settings.RemoteViewEnabled;
        RemoteViewShareUsage = _settings.RemoteViewShareUsage;
        if (_settings.RemoteViewEnabled && !RemoteViewIds.IsValidId(_settings.RemoteViewId))
        {
            // Normally minted by the enable handler; covers the case where the
            // checkbox was already on.
            _settings.RemoteViewId = RemoteViewIds.MintWriteId();
        }

        // The handlers above only run for values that changed on screen; this
        // catches every other way the import moved the sharing target, and
        // the import's one save keeps any removal it queued.
        _ = _remoteViewUploader?.Sharing.Reconcile();

        ApplyImportedHotkey();

        // These setters compare against _settings, which already holds the
        // imported values, so they are refreshed explicitly.
        Services.ThemeService.Apply(_settings.Theme, _settings.DarkPalette);
        OnPropertyChanged(nameof(SelectedTheme));
        OnPropertyChanged(nameof(SelectedDarkPalette));
        OnPropertyChanged(nameof(SelectedSessionActivationScheduleStart));
        OnPropertyChanged(nameof(SelectedSessionActivationScheduleEnd));
        OnPropertyChanged(nameof(SelectedHistoryRetentionOption));
        NotifySessionActivationScheduleDescriptionChanged();
        OnPropertyChanged(nameof(CanAutoStartZaiFiveHourWindow));
        RemoteViewQrImage = null;
        RemoteViewMessage = DescribeRemoteViewUrlProblems();
        OnPropertyChanged(nameof(ShareLink));
        OnPropertyChanged(nameof(RemoteViewHint));

        _accountSources?.Reload();
        _analytics.Invalidate();
        RebuildProviderRows();
        AccountsRestartMessage = string.Empty;
        _pulseOrchestrator.RepublishLastState();
    }

    private void ApplyImportedHotkey()
    {
        _suppressHotkeyChange = true;
        try
        {
            HotkeyEnabled = _settings.HotkeyEnabled;
            Hotkey = _settings.Hotkey;

            var applied = _hotkeyService.Apply(_settings.HotkeyEnabled, _settings.Hotkey);
            if (!applied.IsSuccess)
            {
                // Same outcome as a rejected shortcut typed by hand: it stays off
                // until the user picks one that works on this computer.
                _hotkeyService.Apply(false, _settings.Hotkey);
                _settings.HotkeyEnabled = false;
                HotkeyEnabled = false;
                HotkeyStatus = applied.Error;
                return;
            }

            if (_settings.HotkeyEnabled)
            {
                _settings.Hotkey = applied.NormalizedHotkey;
                Hotkey = applied.NormalizedHotkey;
                HotkeyStatus = $"Active: {applied.NormalizedHotkey}";
            }
            else
            {
                HotkeyStatus = "Global shortcut is off.";
            }
        }
        finally
        {
            _suppressHotkeyChange = false;
        }
    }

    private string DescribeImportResult(SettingsImportResult result)
    {
        var lines = new List<string>
        {
            "Settings imported and applied. If Claude or Codex shows as signed out, use Relogin in Accounts."
        };

        if (result.MissingAccountFolders.Count > 0)
        {
            lines.Add("These account folders were not found on this computer. Use Relogin to sign in there, or Edit to pick the right folder:");
            lines.AddRange(result.MissingAccountFolders.Select(account =>
                $"  {MonitoredAccountSettings.NormalizeDisplayName(account.DisplayName, account.Id)}: {account.ConfigDir}"));
        }

        if (_settings.CopilotEnabled && !HasCopilotToken)
        {
            lines.Add("Copilot is on but has no token here. Add it with Edit on the Copilot account.");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string AccountCountText(int count) => count == 1 ? "1 account" : string.Create(CultureInfo.InvariantCulture, $"{count} accounts");

    private async Task LoadCopilotTokenStatusAsync()
    {
        try
        {
            var token = await _credentialVault.LoadAsync(CredentialKeys.CopilotToken, CancellationToken.None);
            HasCopilotToken = !string.IsNullOrWhiteSpace(token);
            CopilotTokenStatus = HasCopilotToken ? string.Empty : "Copilot token not set.";
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Copilot token load failed: {ex.Message}");
            CopilotTokenStatus = "Could not load Copilot token.";
        }
    }


    /// <summary>
    /// Persists settings without blocking the UI thread. Failures are logged and
    /// shown to the user instead of surfacing much later as an unobserved task
    /// exception, and the caller never sees a faulted task it forgot to await.
    /// </summary>
    private void SaveSettingsInBackground()
    {
        if (_isApplyingImport)
        {
            // The import finishes with one awaited save of the complete result.
            return;
        }

        Task saving = SaveSettingsAsync();
        // SaveSettingsAsync handles its own failures, so this task can never
        // fault and there is no unobserved-exception path left behind.
        _ = saving;
    }

    private async Task SaveSettingsAsync()
    {
        try
        {
            await _settingsStore.SaveAsync(_settings, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Saving settings failed");
            AccountsRestartMessage = "Could not save settings. Check that %LOCALAPPDATA%\\AIUsageTray is writable.";
        }
    }

    private static bool GetStartupRegistryValue()
    {
        try
        {
            // The "Start at login" state is whichever of these is set. Either
            // is sufficient for Windows to launch the app on login; we write
            // both on enable.
            if (HasRegistryValue())
            {
                return true;
            }
            return GetStartupShortcutPath() is not null;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasRegistryValue()
    {
        using var key = Registry.CurrentUser.OpenSubKey(StartupRegistryKey, false);
        return key?.GetValue(AppName) is not null;
    }

    private static string? GetStartupShortcutPath()
    {
        try
        {
            var startupDir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            var candidate = Path.Combine(startupDir, StartupShortcutName);
            return File.Exists(candidate) ? candidate : null;
        }
        catch
        {
            return null;
        }
    }

    private static void SetStartupRegistryValue(bool enable)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath))
        {
            return;
        }

        // 1. Registry: HKCU\...\Run\AiUsageTray = "path"
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRegistryKey, true);
            if (key is not null)
            {
                if (enable)
                {
                    key.SetValue(AppName, $"\"{exePath}\"");
                }
                else
                {
                    key.DeleteValue(AppName, false);
                }
            }
        }
        catch
        {
            // Registry writes can fail under locked-down policies; the
            // startup-folder shortcut below is our backup.
        }

        // 2. Startup-folder shortcut: belt-and-suspenders. Some Windows
        // configurations or cleanup tools strip Run-key entries but leave
        // the Startup folder alone. We write both so the app survives
        // either path.
        try
        {
            WriteStartupShortcut(enable, exePath);
        }
        catch
        {
            // Best effort. If both writes fail, the user can still launch
            // AIUsageTray manually or via Task Scheduler.
        }
    }

    private static void WriteStartupShortcut(bool enable, string exePath)
    {
        var startupDir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        var shortcutPath = Path.Combine(startupDir, StartupShortcutName);

        if (!enable)
        {
            if (File.Exists(shortcutPath))
            {
                File.Delete(shortcutPath);
            }
            return;
        }

        // Create the Startup folder if it doesn't exist (rare on a fresh
        // user profile, but defensively correct).
        Directory.CreateDirectory(startupDir);

        // Use WScript.Shell via late-bound COM to create the .lnk without
        // taking a hard COM reference in the .csproj.
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null)
        {
            return;
        }

        dynamic shell = Activator.CreateInstance(shellType)!;
        try
        {
            var shortcut = shell.CreateShortcut(shortcutPath);
            try
            {
                shortcut.TargetPath = exePath;
                shortcut.WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty;
                shortcut.WindowStyle = 7; // WS_MINIMIZE: start minimized to tray
                shortcut.Description = "AI Usage Tray: monitors Claude, Codex, Z.AI and Copilot usage";
                shortcut.Save();
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shortcut);
            }
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
        }
    }
}

public sealed record RefreshOption(int Minutes, string Label)
{
    public override string ToString() => Label;
}

/// <summary>A usage-history retention choice; 0 days keeps everything.</summary>
public sealed record RetentionOption(int Days, string Label)
{
    public override string ToString() => Label;
}

public sealed record ThemeOption(string Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record FloatingPanelPositionOption(string Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record SessionActivationHourOption(int Hour, string Label)
{
    public override string ToString() => Label;
}
