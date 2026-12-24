using costats.Application.Settings;

namespace costats.App.ViewModels;

public sealed record ProviderRowViewModel(
    string Kind,
    string? AccountId,
    string Name,
    string Detail,
    bool IsPrimary = false,
    bool IsShownInFloatingPanel = true,
    bool CanChangeFloatingPanelSelection = true,
    bool UsageAlertsEnabled = false,
    int UsageAlertThreshold = 90,
    bool IsShownInRemoteView = true,
    bool CanChangeRemoteViewSelection = true,
    bool HasUsageAlerts = true)
{
    /// <summary>The pulse provider id this row maps to ("claude:x", "codex:x", "zai", "copilot", "antigravity").</summary>
    public string ProviderId => AccountId is null ? Kind : $"{Kind}:{AccountId}";

    public string PrimaryGlyph => IsPrimary ? "★" : "☆";

    public bool IsCodex => string.Equals(Kind, "codex", StringComparison.OrdinalIgnoreCase);

    public bool CanRelogin =>
        string.Equals(Kind, "claude", StringComparison.OrdinalIgnoreCase) || IsCodex;

    public bool IsAntigravity => string.Equals(Kind, "antigravity", StringComparison.OrdinalIgnoreCase);

    public string KindLabel => Kind switch
    {
        ApiOrganizationSettings.OpenAiType => "OpenAI API",
        "claude" => "Claude",
        "codex" => "Codex",
        "zai" => "Z.AI",
        "copilot" => "Copilot",
        "antigravity" => "Antigravity",
        _ => Kind
    };
}
