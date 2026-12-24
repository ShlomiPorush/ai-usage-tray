using costats.Application.Security;

namespace costats.Application.Settings;

public sealed class ApiOrganizationStore(AppSettings settings, ICredentialVault vault)
{
    public async Task<bool> AddAsync(string displayName, decimal? monthlyBudgetUsd, string key)
    {
        var organization = new ApiOrganizationSettings
        {
            Id = Guid.NewGuid().ToString("N"),
            Type = ApiOrganizationSettings.OpenAiType,
            DisplayName = NormalizeName(displayName),
            MonthlyBudgetUsd = monthlyBudgetUsd
        };
        if (!await TrySaveKeyAsync(organization, key))
        {
            return false;
        }

        lock (settings.SyncRoot)
        {
            settings.ApiOrganizations = [.. settings.ApiOrganizations, organization];
        }

        return true;
    }

    public async Task<bool> UpdateAsync(string id, string displayName, decimal? monthlyBudgetUsd, string? newKey)
    {
        if (settings.FindApiOrganization(id) is not { } organization ||
            (!string.IsNullOrWhiteSpace(newKey) && !await TrySaveKeyAsync(organization, newKey)))
        {
            return false;
        }

        lock (settings.SyncRoot)
        {
            organization.DisplayName = NormalizeName(displayName);
            organization.MonthlyBudgetUsd = monthlyBudgetUsd;
        }

        return true;
    }

    public async Task<bool> RemoveAsync(string id)
    {
        if (settings.FindApiOrganization(id) is not { } organization)
        {
            return false;
        }

        try
        {
            await vault.DeleteAsync(organization.CredentialKey, CancellationToken.None);
            if (await vault.LoadAsync(organization.CredentialKey, CancellationToken.None) is not null)
            {
                return false;
            }
        }
        catch (Exception)
        {
            return false;
        }

        lock (settings.SyncRoot)
        {
            settings.ApiOrganizations = [.. settings.ApiOrganizations.Where(other => !ReferenceEquals(other, organization))];
        }

        return true;
    }

    private async Task<bool> TrySaveKeyAsync(ApiOrganizationSettings organization, string key)
    {
        try
        {
            await vault.SaveAsync(organization.CredentialKey, key.Trim(), CancellationToken.None);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string NormalizeName(string displayName) =>
        MonitoredAccountSettings.NormalizeDisplayName(displayName, ApiOrganizationSettings.OpenAiDefaultName);
}
