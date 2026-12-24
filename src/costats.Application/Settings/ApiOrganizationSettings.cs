using System.Globalization;
using System.Text.Json.Serialization;
using costats.Core.Tray;

namespace costats.Application.Settings;

public sealed class ApiOrganizationSettings
{
    public const string OpenAiType = TrayAccountFilter.OpenAiApiKind;
    public const string OpenAiDefaultName = "OpenAI API";

    public string Id { get; set; } = string.Empty;

    public string Type { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public decimal? MonthlyBudgetUsd { get; set; }

    [JsonIgnore]
    public bool IsSupported =>
        !string.IsNullOrWhiteSpace(Id) &&
        string.Equals(Type, OpenAiType, StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public string ProviderId => $"{OpenAiType}:{Id}";

    [JsonIgnore]
    public string CredentialKey => $"api-organization.{Id}";

    public static bool TryParseBudget(string? text, out decimal? budget)
    {
        budget = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (!decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed) ||
            parsed <= 0)
        {
            return false;
        }

        budget = parsed;
        return true;
    }
}
