using costats.Core.RemoteView;
using costats.Core.Tray;
using costats.Application.Windowing;

namespace costats.Application.Settings;

public sealed class AppSettings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    /// <summary>
    /// Held while settings are serialized for a save, and by any change of
    /// several settings that must never be saved half done (such as leaving
    /// a usage sharing target together with its pending removal).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public object SyncRoot { get; } = new();

    /// <summary>
    /// Persisted first-run state. Null in settings written before onboarding
    /// existed, which is deliberately treated as an existing completed setup.
    /// </summary>
    public string? OnboardingState { get; set; }

    /// <summary>
    /// True only when the settings file did not exist at startup. This is
    /// runtime metadata and is never written to user settings.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsFirstRun { get; set; }

    /// <summary>
    /// Shows the guided window on a genuinely fresh install, or resumes a flow
    /// that was interrupted after it started. Legacy settings with a null state
    /// do not opt existing users into onboarding.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ShouldShowInitialOnboarding =>
        string.Equals(OnboardingState, OnboardingStates.Started, StringComparison.OrdinalIgnoreCase) ||
        (IsFirstRun && string.IsNullOrWhiteSpace(OnboardingState));

    /// <summary>Shows the compact setup prompt inside the widget after dismissal.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ShouldShowOnboardingFallback =>
        string.Equals(OnboardingState, OnboardingStates.Dismissed, StringComparison.OrdinalIgnoreCase);

    public int RefreshMinutes { get; set; } = 5;
    public bool HotkeyEnabled { get; set; } = true;
    public string Hotkey { get; set; } = "Ctrl+Alt+U";
    public bool StartAtLogin { get; set; } = false;

    /// <summary>Whether update checks run automatically in the background.</summary>
    public bool AutomaticUpdateChecksEnabled { get; set; } = true;

    /// <summary>Retention choices offered in Settings, in days; 0 keeps everything.</summary>
    public static readonly IReadOnlyList<int> UsageHistoryRetentionChoices = [365, 730, 0];

    /// <summary>The default usage-history retention: two years.</summary>
    public const int DefaultUsageHistoryRetentionDays = 730;

    private int usageHistoryRetentionDays = DefaultUsageHistoryRetentionDays;

    /// <summary>
    /// How many days of local usage history to keep after the agents delete
    /// their logs: one of <see cref="UsageHistoryRetentionChoices"/>, where 0
    /// keeps everything. Any other value falls back to the default.
    /// </summary>
    public int UsageHistoryRetentionDays
    {
        get => usageHistoryRetentionDays;
        set => usageHistoryRetentionDays = UsageHistoryRetentionChoices.Contains(value)
            ? value
            : DefaultUsageHistoryRetentionDays;
    }

    /// <summary>
    /// Writes a detailed diagnostic log to <c>logs\debug</c> next to the normal
    /// log. Off by default; it turns itself off after
    /// <c>DebugLoggingPolicy.Lifetime</c> and the debug log is deleted when it
    /// does. Per-machine diagnostics, so it is never exported.
    /// </summary>
    public bool DebugLoggingEnabled { get; set; } = false;

    /// <summary>When debug logging was last turned on (UTC); drives the automatic switch-off.</summary>
    public DateTimeOffset? DebugLoggingEnabledAt { get; set; }

    /// <summary>
    /// Whether the GitHub Copilot personal usage provider is enabled.
    /// </summary>
    public bool CopilotEnabled { get; set; } = false;

    /// <summary>Default minimum time between two Antigravity checks, in minutes.</summary>
    public const int DefaultAntigravityMinIntervalMinutes = 15;

    /// <summary>Shortest allowed time between two Antigravity checks, in minutes.</summary>
    public const int MinAntigravityIntervalMinutes = 5;

    /// <summary>Longest allowed time between two Antigravity checks, in minutes.</summary>
    public const int MaxAntigravityIntervalMinutes = 240;

    /// <summary>
    /// Whether the Google Antigravity provider is enabled. When on, the app
    /// starts the official agy CLI briefly in the background to read the quota.
    /// </summary>
    public bool AntigravityEnabled { get; set; } = false;

    private int antigravityMinIntervalMinutes = DefaultAntigravityMinIntervalMinutes;

    /// <summary>
    /// Minimum minutes between two Antigravity checks (each one starts agy
    /// briefly), clamped to 5 through 240.
    /// </summary>
    public int AntigravityMinIntervalMinutes
    {
        get => antigravityMinIntervalMinutes;
        set => antigravityMinIntervalMinutes = Math.Clamp(value, MinAntigravityIntervalMinutes, MaxAntigravityIntervalMinutes);
    }

    /// <summary>
    /// Runtime only: set for preview and screenshot runs so they never start
    /// agy. Never written to settings.json, so a preview cannot turn the
    /// provider off for real.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool AntigravityProbeSuppressed { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool SessionActivationSuppressed { get; set; }

    /// <summary>
    /// When true, the widget overview cards also show each window's reset
    /// countdown. Off by default to keep the overview compact.
    /// </summary>
    public bool ShowOverviewResetTimes { get; set; } = false;

    /// <summary>
    /// When true, desktop quota numbers and progress bars show the remaining
    /// share instead of the used share. Risk colours still describe the same
    /// quota state, so more capacity is green and near-exhaustion is red.
    /// </summary>
    public bool ShowRemainingPercentages { get; set; } = false;

    /// <summary>
    /// When true, compact tray text lists Weekly before Session. This is the
    /// default; disabling it restores the original Session-before-Weekly order.
    /// </summary>
    public bool ShowWeeklyBeforeSession { get; set; } = true;

    /// <summary>
    /// Master opt-in for local and remote usage alerts. Account selections and
    /// thresholds are retained while this is off so the feature can be paused
    /// without losing its configuration.
    /// </summary>
    public bool UsageAlertsEnabled { get; set; } = false;

    /// <summary>When true, selected accounts also notify after a weekly usage reset.</summary>
    public bool UsageResetAlertsEnabled { get; set; } = false;

    private List<UsageAlertRuleSettings> usageAlertRules = [];

    /// <summary>
    /// Per-provider alert choices. Missing providers are disabled and use the
    /// 90 percent default when first configured, so adding an account never
    /// silently opts it into notifications.
    /// </summary>
    public List<UsageAlertRuleSettings> UsageAlertRules
    {
        get => usageAlertRules;
        set => usageAlertRules = NormalizeUsageAlertRules(value);
    }

    public bool IsUsageAlertProviderEnabled(string providerId) =>
        FindUsageAlertRule(providerId)?.Enabled ?? false;

    public int GetUsageAlertThreshold(string providerId) =>
        FindUsageAlertRule(providerId)?.ThresholdPercent ?? UsageAlertRuleSettings.DefaultThresholdPercent;

    public void SetUsageAlertRule(string providerId, bool enabled, int thresholdPercent)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return;
        }

        var normalized = providerId.Trim();
        var rule = FindUsageAlertRule(normalized);
        if (rule is null)
        {
            rule = new UsageAlertRuleSettings { ProviderId = normalized };
            usageAlertRules.Add(rule);
        }

        rule.Enabled = enabled;
        rule.ThresholdPercent = thresholdPercent;
    }

    public void RemoveUsageAlertRule(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return;
        }

        usageAlertRules.RemoveAll(rule =>
            string.Equals(rule.ProviderId, providerId.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private UsageAlertRuleSettings? FindUsageAlertRule(string providerId) =>
        string.IsNullOrWhiteSpace(providerId)
            ? null
            : usageAlertRules.FirstOrDefault(rule =>
                string.Equals(rule.ProviderId, providerId.Trim(), StringComparison.OrdinalIgnoreCase));

    private static List<UsageAlertRuleSettings> NormalizeUsageAlertRules(
        IEnumerable<UsageAlertRuleSettings>? rules) =>
        (rules ?? [])
            .Where(rule => !string.IsNullOrWhiteSpace(rule.ProviderId))
            .GroupBy(rule => rule.ProviderId.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var source = group.Last();
                return new UsageAlertRuleSettings
                {
                    ProviderId = group.Key,
                    Enabled = source.Enabled,
                    ThresholdPercent = source.ThresholdPercent
                };
            })
            .ToList();

    /// <summary>
    /// Shows the compact movable status panel independently of the main tray
    /// widget. The panel remains topmost until disabled or closed.
    /// </summary>
    public bool ShowFloatingStatusPanel { get; set; } = false;

    /// <summary>User-selected floating panel dimensions in device-independent pixels.</summary>
    public double? FloatingPanelWidth { get; set; }
    public double? FloatingPanelHeight { get; set; }

    private string floatingPanelPosition = FloatingPanelPlacementCalculator.BottomRightSetting;

    /// <summary>
    /// Work-area corner used when the floating panel opens and whenever its
    /// content size changes before the user drags it manually.
    /// </summary>
    public string FloatingPanelPosition
    {
        get => floatingPanelPosition;
        set => floatingPanelPosition = FloatingPanelPlacementCalculator.NormalizeSetting(value);
    }

    private List<string> floatingPanelHiddenProviderIds = [];

    /// <summary>
    /// Provider ids hidden only from the always-on floating panel. An empty
    /// list means every configured provider is visible, including providers
    /// added after the preference was saved.
    /// </summary>
    public List<string> FloatingPanelHiddenProviderIds
    {
        get => floatingPanelHiddenProviderIds;
        set => floatingPanelHiddenProviderIds = NormalizeProviderIds(value);
    }

    public bool IsFloatingPanelProviderVisible(string providerId) =>
        !string.IsNullOrWhiteSpace(providerId) &&
        !floatingPanelHiddenProviderIds.Contains(providerId.Trim(), StringComparer.OrdinalIgnoreCase);

    public void SetFloatingPanelProviderVisible(string providerId, bool visible)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return;
        }

        var normalized = providerId.Trim();
        floatingPanelHiddenProviderIds.RemoveAll(id =>
            string.Equals(id, normalized, StringComparison.OrdinalIgnoreCase));
        if (!visible)
        {
            floatingPanelHiddenProviderIds.Add(normalized);
        }
    }

    /// <summary>
    /// Repairs a hand-edited selection that hides every currently configured
    /// provider. Returns true when the selection was reset to show all.
    /// </summary>
    public bool EnsureFloatingPanelHasVisibleProvider(IEnumerable<string> providerIds)
    {
        ArgumentNullException.ThrowIfNull(providerIds);
        var current = NormalizeProviderIds(providerIds);
        if (current.Count == 0 || current.Any(IsFloatingPanelProviderVisible))
        {
            return false;
        }

        foreach (var providerId in current)
        {
            SetFloatingPanelProviderVisible(providerId, visible: true);
        }

        return true;
    }

    private List<string> remoteViewHiddenProviderIds = [];

    public List<string> RemoteViewHiddenProviderIds
    {
        get => remoteViewHiddenProviderIds;
        set => remoteViewHiddenProviderIds = NormalizeProviderIds(value);
    }

    public bool IsShownInRemoteView(string providerId) =>
        !string.IsNullOrWhiteSpace(providerId) &&
        !remoteViewHiddenProviderIds.Contains(providerId.Trim(), StringComparer.OrdinalIgnoreCase);

    public void SetShownInRemoteView(string providerId, bool shown)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return;
        }

        var normalized = providerId.Trim();
        var others = remoteViewHiddenProviderIds
            .Where(id => !string.Equals(id, normalized, StringComparison.OrdinalIgnoreCase));
        remoteViewHiddenProviderIds = shown ? [.. others] : [.. others, normalized];
    }

    private static List<string> NormalizeProviderIds(IEnumerable<string>? providerIds) =>
        (providerIds ?? [])
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Reads the short-lived development setting that incorrectly applied
    /// always-on behavior to the main widget. It is omitted on the next save.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("keepWidgetOpen")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyKeepWidgetOpen
    {
        get => null;
        set
        {
            if (value == true)
            {
                ShowFloatingStatusPanel = true;
            }
        }
    }

    private bool legacyAutoStartClaude;
    private bool legacyAutoStartCodex;

    [System.Text.Json.Serialization.JsonPropertyName("autoStartClaudeFiveHourWindow")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyAutoStartClaudeFiveHourWindow
    {
        get => null;
        set => legacyAutoStartClaude = value == true;
    }

    [System.Text.Json.Serialization.JsonPropertyName("autoStartCodexFiveHourWindow")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyAutoStartCodexFiveHourWindow
    {
        get => null;
        set => legacyAutoStartCodex = value == true;
    }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized()
    {
        foreach (var account in Accounts ?? [])
        {
            if (account is not null &&
                ((account.IsClaude && legacyAutoStartClaude) || (account.IsCodex && legacyAutoStartCodex)))
            {
                account.AutoStartFiveHourWindow = true;
            }
        }
    }

    /// <summary>
    /// The Z.AI equivalent, using Claude Code with the coding-plan endpoint and
    /// GLM-4.5-Air.
    /// </summary>
    public bool AutoStartZaiFiveHourWindow { get; set; } = false;

    /// <summary>
    /// When enabled, automatic session prompts may start only inside the local
    /// daily window defined below. Off preserves the always-on behavior.
    /// </summary>
    public bool SessionActivationScheduleEnabled { get; set; } = false;

    /// <summary>Inclusive local hour at which automatic session starts become eligible.</summary>
    public int SessionActivationScheduleStartHour { get; set; } = 6;

    /// <summary>Exclusive local hour after which automatic session starts wait.</summary>
    public int SessionActivationScheduleEndHour { get; set; } = 18;

    /// <summary>
    /// UI theme: "system" (follow Windows apps theme), "light" or "dark".
    /// </summary>
    public string Theme { get; set; } = "system";

    /// <summary>
    /// Palette used whenever the theme resolves to dark: "neutral-charcoal"
    /// (default) or "blue-steel" (the original dark palette). An unknown value
    /// falls back to the default.
    /// </summary>
    public string DarkPalette { get; set; } = "neutral-charcoal";

    /// <summary>
    /// Provider id of the primary account (e.g. "claude:claude-1", "codex:codex-2",
    /// "zai", "copilot"). When set, the tray icon shows this account's status and
    /// the account is pinned to the top of the widget overview. Null keeps the
    /// default behaviour: the icon reflects the worst window across all accounts.
    /// </summary>
    public string? PrimaryAccountId { get; set; }

    /// <summary>
    /// When true, every usage refresh also uploads a small non-sensitive
    /// snapshot (provider, account nickname, plan, usage percentages and reset
    /// times) to <see cref="RemoteViewUploadUrl"/> so it can be read from a
    /// phone. Off by default: nothing leaves the machine unless asked for.
    /// </summary>
    public bool RemoteViewEnabled { get; set; } = false;

    /// <summary>
    /// The secret write id: 32 lowercase hex characters that authorise uploading
    /// and deleting this machine's snapshot. Minted the first time remote view is
    /// enabled and then kept, so the share link stays stable. It never leaves the
    /// app: the link carries the derived <see cref="RemoteViewReadId"/> instead.
    /// </summary>
    public string? RemoteViewId { get; set; }

    /// <summary>
    /// Base URL of the remote-view upload endpoint, e.g.
    /// <c>https://usage-api.example.com</c>. Snapshots are PUT to
    /// <c>{url}/u/{writeId}</c>. Must be https (or http on a loopback host);
    /// anything else turns uploads off instead of falling back to the default.
    /// </summary>
    public string? RemoteViewUploadUrl { get; set; }

    /// <summary>
    /// Base URL of the public viewer page, e.g. <c>https://usage.example.com</c>.
    /// The shareable link is <c>{url}/?id={readId}</c>. Same https rule as
    /// <see cref="RemoteViewUploadUrl"/>.
    /// </summary>
    public string? RemoteViewPageUrl { get; set; }

    /// <summary>
    /// When true, and remote view is on, the usage report of the Usage
    /// window (tokens, requests and estimated cost per day and hour, per
    /// account nickname and model) is also shared through the remote view.
    /// Off by default and separate from <see cref="RemoteViewEnabled"/>.
    /// </summary>
    public bool RemoteViewShareUsage { get; set; } = false;

    /// <summary>
    /// The last write sequence given to a usage write. Every usage write
    /// takes a larger one, saved before it is sent, so the relay can tell an
    /// older write from a newer one even across restarts.
    /// </summary>
    public long RemoteUsageLastSeq { get; set; }

    /// <summary>
    /// Removals of a shared usage report that have not been confirmed yet,
    /// each bound to the link and sequence it was made for. Retried until the
    /// relay confirms them, whatever the sharing settings say now.
    /// </summary>
    public List<RemoteUsagePendingDelete> RemoteUsagePendingDeletes { get; set; } = [];

    /// <summary>
    /// Upload endpoint shipped with the app, read at startup from
    /// <c>appsettings.json</c> (<c>Costats:RemoteView:UploadUrl</c>). Never
    /// serialized: it is an app default, not user state, so a later release can
    /// move the service without a stale copy in the user's settings file
    /// overriding it.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DefaultRemoteViewUploadUrl { get; set; }

    /// <summary>
    /// Viewer page shipped with the app, read at startup from
    /// <c>appsettings.json</c> (<c>Costats:RemoteView:PageUrl</c>). Never
    /// serialized, for the same reason as
    /// <see cref="DefaultRemoteViewUploadUrl"/>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DefaultRemoteViewPageUrl { get; set; }

    /// <summary>
    /// Key used to sign remote-view uploads, read at startup from
    /// <c>appsettings.json</c> (<c>Costats:RemoteView:SigningKey</c>). Never
    /// serialized, for the same reason as
    /// <see cref="DefaultRemoteViewUploadUrl"/>. Blank or unset falls back to
    /// <see cref="RemoteViewSignature.DefaultSigningKey"/>, which is public;
    /// only a self-hosted relay configured with a matching
    /// <c>SNAPSHOT_SIGNING_KEY</c> gains anything from a private value.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DefaultRemoteViewSigningKey { get; set; }

    /// <summary>
    /// The signing key actually used. Never null: an unconfigured build signs
    /// with the public default, which the relay still accepts.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string EffectiveRemoteViewSigningKey =>
        RemoteViewSignature.ResolveKey(DefaultRemoteViewSigningKey);

    /// <summary>
    /// Upload endpoint actually used, resolved fail-closed by
    /// <see cref="ResolveEndpoint"/>: the user's own value when it passes the
    /// https rule, null when they set one that does not, and the built-in
    /// default only when they set none.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? EffectiveRemoteViewUploadUrl =>
        ResolveEndpoint(RemoteViewUploadUrl, DefaultRemoteViewUploadUrl);

    /// <summary>
    /// Viewer page actually used, resolved like
    /// <see cref="EffectiveRemoteViewUploadUrl"/>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? EffectiveRemoteViewPageUrl =>
        ResolveEndpoint(RemoteViewPageUrl, DefaultRemoteViewPageUrl);

    /// <summary>
    /// Picks the endpoint to use. A user value that fails the https rule
    /// resolves to null rather than to the shipped default: the snapshot and
    /// the secret write id must never go to the built-in relay when the user
    /// pointed the app somewhere else, even if what they typed is unusable.
    /// Remote view then stays inert until they fix or clear the value. The
    /// default applies only when the user value is absent or blank.
    /// </summary>
    private static string? ResolveEndpoint(string? userValue, string? shippedDefault) =>
        string.IsNullOrWhiteSpace(userValue)
            ? RemoteViewEndpoints.Normalize(shippedDefault)
            : RemoteViewEndpoints.Normalize(userValue);

    /// <summary>
    /// The public id derived from <see cref="RemoteViewId"/>: what the share
    /// link carries, and the only id a reader ever sees. Null when no valid
    /// write id has been minted yet.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? RemoteViewReadId => RemoteViewIds.TryDeriveReadId(RemoteViewId);

    /// <summary>
    /// The link to open the remote view in a browser, or null while remote view
    /// is off or not fully configured. Built in one place so Settings and the
    /// widget can never disagree about the URL.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? RemoteViewShareLink
    {
        get
        {
            var page = EffectiveRemoteViewPageUrl;
            var readId = RemoteViewReadId;
            return RemoteViewEnabled && page is not null && readId is not null
                ? $"{page.TrimEnd('/')}/?id={readId}"
                : null;
        }
    }

    /// <summary>
    /// True when the build ships a complete remote-view service, so Settings can
    /// hide the endpoint boxes and remote view becomes a single checkbox. A
    /// default that fails the https rule does not count: the boxes stay visible
    /// rather than leaving the user with a silently inert feature.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasRemoteViewDefaults =>
        RemoteViewEndpoints.IsAllowed(DefaultRemoteViewUploadUrl) &&
        RemoteViewEndpoints.IsAllowed(DefaultRemoteViewPageUrl);

    /// <summary>True when any Z.AI API key is configured.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasZaiKey =>
        !string.IsNullOrWhiteSpace(ZAiCodingApiKey) || !string.IsNullOrWhiteSpace(ZAiApiKey);

    /// <summary>True when the coding-plan key required for GLM session activation is configured.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasZaiCodingKey => !string.IsNullOrWhiteSpace(ZAiCodingApiKey);

    /// <summary>
    /// API key for the Z.AI / GLM coding-plan quota endpoint
    /// (<c>https://api.z.ai/api/monitor/usage/quota/limit</c>). When empty, the
    /// coding-plan path is skipped. Get the key from
    /// <c>https://z.ai/manage-apikey</c>.
    /// Never serialized: the secret lives in Windows Credential Manager and is
    /// hydrated into this in-memory property by the settings store.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ZAiCodingApiKey { get; set; }

    /// <summary>
    /// Bearer token for the Z.AI standard pay-as-you-go usage endpoint
    /// (<c>https://api.z.ai/api/paas/v4/usage</c>). Used as a fallback when
    /// no coding plan is configured. Get the key from
    /// <c>https://z.ai/manage-apikey</c>.
    /// Never serialized, for the same reason as
    /// <see cref="ZAiCodingApiKey"/>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ZAiApiKey { get; set; }

    /// <summary>
    /// Display name for the Z.AI / GLM provider in the tray tooltip and
    /// the click panel. Default is "GLM".
    /// </summary>
    public string ZAiDisplayName { get; set; } = "GLM";

    /// <summary>
    /// All monitored accounts (any mix of Claude and Codex, any count). Each
    /// account points at its own profile folder: CODEX_HOME for Codex accounts,
    /// CLAUDE_CONFIG_DIR for Claude accounts. Codex owns and refreshes its own
    /// credentials; this app never reads tokens for Codex accounts.
    /// </summary>
    public List<MonitoredAccountSettings>? Accounts { get; set; }

    private List<ApiOrganizationSettings> apiOrganizations = [];

    public List<ApiOrganizationSettings> ApiOrganizations
    {
        get => apiOrganizations;
        set => apiOrganizations = [.. (value ?? []).Where(organization => organization is not null)];
    }

    public IReadOnlyList<ApiOrganizationSettings> GetSupportedApiOrganizations() =>
        apiOrganizations.Where(organization => organization.IsSupported).ToList();

    public bool HasUsageAlerts(string providerId) =>
        !TrayAccountFilter.IsApiOrganization(providerId) ||
        GetSupportedApiOrganizations().Any(organization =>
            organization.MonthlyBudgetUsd is not null &&
            string.Equals(organization.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));

    public ApiOrganizationSettings? FindApiOrganization(string id) =>
        GetSupportedApiOrganizations().FirstOrDefault(organization =>
            string.Equals(organization.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Returns the configured accounts, falling back to the standard
    /// <c>~/.claude</c> and <c>~/.codex</c> locations on a fresh install.
    /// The settings store migrates the legacy account shape before this method
    /// is called.
    /// </summary>
    public IReadOnlyList<MonitoredAccountSettings> GetEffectiveAccounts()
    {
        if (Accounts is not null)
        {
            return Accounts.Where(a => a.IsValid).ToList();
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return
        [
            new MonitoredAccountSettings
            {
                Id = "claude-1",
                Type = MonitoredAccountSettings.ClaudeType,
                DisplayName = "Claude",
                ConfigDir = Path.Combine(home, ".claude")
            },
            new MonitoredAccountSettings
            {
                Id = "codex-1",
                Type = MonitoredAccountSettings.CodexType,
                DisplayName = "Codex",
                ConfigDir = Path.Combine(home, ".codex")
            }
        ];
    }
}

/// <summary>
/// A removal of a shared usage report still waiting for the relay to confirm
/// it. Bound to the link it was made for, so a later change of link or a
/// re-enable never redirects or cancels it.
/// </summary>
public sealed class RemoteUsagePendingDelete
{
    /// <summary>The relay's base URL at the time sharing stopped.</summary>
    public string UploadUrl { get; set; } = string.Empty;

    /// <summary>The secret write id the report was shared under.</summary>
    public string WriteId { get; set; } = string.Empty;

    /// <summary>The write sequence the removal carries on every retry.</summary>
    public long Seq { get; set; }
}

/// <summary>One provider's opt-in usage alert configuration.</summary>
public sealed class UsageAlertRuleSettings
{
    public const int DefaultThresholdPercent = 90;

    private int thresholdPercent = DefaultThresholdPercent;

    public string ProviderId { get; set; } = string.Empty;

    public bool Enabled { get; set; }

    public int ThresholdPercent
    {
        get => thresholdPercent;
        set => thresholdPercent = Math.Clamp(value, 1, 100);
    }
}

/// <summary>
/// One monitored account: a provider type plus the local profile folder its
/// credentials live in.
/// </summary>
public sealed class MonitoredAccountSettings
{
    public const string ClaudeType = "claude";
    public const string CodexType = "codex";
    public const int MaximumDisplayNameLength = 24;

    public string Id { get; set => field = value?.Trim() ?? string.Empty; } = string.Empty;

    /// <summary>Either <see cref="ClaudeType"/> or <see cref="CodexType"/>.</summary>
    public string Type { get; set; } = CodexType;

    public string DisplayName { get; set; } = string.Empty;

    /// <summary>CODEX_HOME for Codex accounts, CLAUDE_CONFIG_DIR for Claude accounts.</summary>
    public string ConfigDir { get; set; } = string.Empty;

    public bool AutoStartFiveHourWindow { get; set; }

    public bool IsClaude => string.Equals(Type, ClaudeType, StringComparison.OrdinalIgnoreCase);
    public bool IsCodex => string.Equals(Type, CodexType, StringComparison.OrdinalIgnoreCase);

    public bool IsValid =>
        !string.IsNullOrWhiteSpace(Id) &&
        (IsClaude || IsCodex) &&
        !string.IsNullOrWhiteSpace(ConfigDir);

    public static string NormalizeDisplayName(string? value, string fallback)
    {
        var normalized = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        return normalized.Length <= MaximumDisplayNameLength
            ? normalized
            : normalized[..MaximumDisplayNameLength];
    }
}
