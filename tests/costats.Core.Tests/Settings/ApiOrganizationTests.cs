using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using costats.Application.Security;
using costats.Application.Settings;
using Xunit;

namespace costats.Core.Tests.Settings;

public sealed class ApiOrganizationTests
{
    private static readonly string Key = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    [Theory]
    [InlineData("", true, null)]
    [InlineData("  ", true, null)]
    [InlineData("20", true, "20")]
    [InlineData(" 20.50 ", true, "20.50")]
    [InlineData("50,5", false, null)]
    [InlineData("1,000", false, null)]
    [InlineData("0", false, null)]
    [InlineData("-5", false, null)]
    [InlineData("$20", false, null)]
    [InlineData("1e3", false, null)]
    public void A_budget_is_read_the_same_way_under_every_culture(string text, bool isValid, string? expected)
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            foreach (var name in new[] { "en-US", "de-DE", "he-IL" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
                Assert.Equal(isValid, ApiOrganizationSettings.TryParseBudget(text, out var budget));
                Assert.Equal(expected is null ? null : decimal.Parse(expected, CultureInfo.InvariantCulture), budget);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public async Task An_added_organization_keeps_its_key_only_in_the_vault()
    {
        var (settings, vault, store) = Create();

        Assert.True(await store.AddAsync(" Work ", 50, $" {Key} "));

        var organization = Assert.Single(settings.ApiOrganizations);
        Assert.Equal("Work", organization.DisplayName);
        Assert.Equal(50, organization.MonthlyBudgetUsd);
        Assert.Equal(Key, vault.Secrets[organization.CredentialKey]);
        Assert.DoesNotContain(Key, JsonSerializer.Serialize(settings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Nothing_changes_when_the_key_cannot_be_stored()
    {
        var (settings, vault, store) = Create();
        await store.AddAsync("Work", 50, Key);
        vault.FailWrites = true;

        Assert.False(await store.AddAsync("Other", null, Key));
        Assert.False(await store.UpdateAsync(settings.ApiOrganizations[0].Id, "Renamed", 70, "new"));

        var organization = Assert.Single(settings.ApiOrganizations);
        Assert.Equal(("Work", 50m), (organization.DisplayName, organization.MonthlyBudgetUsd!.Value));
    }

    [Fact]
    public async Task An_edit_without_a_key_keeps_the_stored_one()
    {
        var (settings, vault, store) = Create();
        await store.AddAsync("Work", 50, Key);
        var organization = settings.ApiOrganizations[0];

        Assert.True(await store.UpdateAsync(organization.Id, "Renamed", null, string.Empty));

        Assert.Equal("Renamed", organization.DisplayName);
        Assert.Null(organization.MonthlyBudgetUsd);
        Assert.Equal(Key, vault.Secrets[organization.CredentialKey]);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task An_organization_stays_when_its_key_may_still_be_stored(bool ignoreDeletes, bool failReads)
    {
        var (settings, vault, store) = Create();
        await store.AddAsync("Work", null, Key);
        vault.IgnoreDeletes = ignoreDeletes;
        vault.FailReads = failReads;

        Assert.False(await store.RemoveAsync(settings.ApiOrganizations[0].Id));
        Assert.Single(settings.ApiOrganizations);
    }

    [Fact]
    public async Task Removing_an_organization_removes_its_key()
    {
        var (settings, vault, store) = Create();
        await store.AddAsync("Work", null, Key);

        Assert.True(await store.RemoveAsync(settings.ApiOrganizations[0].Id));
        Assert.Empty(settings.ApiOrganizations);
        Assert.Empty(vault.Secrets);
    }

    [Fact]
    public void An_organization_of_an_unknown_type_is_kept_in_the_file_but_not_used()
    {
        const string json = """{"apiOrganizations":[null,{"id":"a","type":"later-provider"},{"id":"b","type":"openai-api"}]}""";
        var settings = JsonSerializer.Deserialize<AppSettings>(json, SettingsJson.SerializerOptions)!;

        Assert.Equal("b", Assert.Single(settings.GetSupportedApiOrganizations()).Id);
        Assert.Contains("later-provider", JsonSerializer.Serialize(settings, SettingsJson.SerializerOptions), StringComparison.Ordinal);
    }

    [Fact]
    public void Only_an_organization_with_a_budget_has_usage_alerts()
    {
        var withBudget = new ApiOrganizationSettings { Id = "a", Type = ApiOrganizationSettings.OpenAiType, MonthlyBudgetUsd = 5 };
        var withoutBudget = new ApiOrganizationSettings { Id = "b", Type = ApiOrganizationSettings.OpenAiType };
        var settings = new AppSettings { ApiOrganizations = [withBudget, withoutBudget] };

        Assert.True(settings.HasUsageAlerts(withBudget.ProviderId));
        Assert.False(settings.HasUsageAlerts(withoutBudget.ProviderId));
        Assert.True(settings.HasUsageAlerts("claude:claude-1"));
    }

    [Fact]
    public void An_account_id_from_a_file_has_no_spaces_around_it()
    {
        var account = System.Text.Json.JsonSerializer.Deserialize<MonitoredAccountSettings>("""{ "Id": " work " }""");

        Assert.Equal("work", account?.Id);
    }

    [Fact]
    public void An_import_keeps_local_organizations_with_their_alert_and_never_shows_a_hidden_account()
    {
        var local = new AppSettings
        {
            PrimaryAccountId = "openai-api:local",
            ApiOrganizations = [new() { Id = "local", Type = ApiOrganizationSettings.OpenAiType }]
        };
        local.SetUsageAlertRule("openai-api:local", enabled: true, thresholdPercent: 70);
        local.SetFloatingPanelProviderVisible("openai-api:local", visible: false);
        local.SetShownInRemoteView("openai-api:local", shown: false);
        local.SetShownInRemoteView("zai", shown: false);
        var other = new AppSettings
        {
            PrimaryAccountId = "openai-api:foreign",
            ApiOrganizations = [new() { Id = "foreign", Type = ApiOrganizationSettings.OpenAiType, DisplayName = "Foreign" }]
        };
        other.SetUsageAlertRule("openai-api:foreign", enabled: true, thresholdPercent: 60);
        other.SetShownInRemoteView("claude:claude-1", shown: false);
        var json = SettingsTransfer.Export(other, "1", DateTimeOffset.UnixEpoch, @"C:\Users\a");

        SettingsTransfer.Apply(local, SettingsTransfer.Parse(json).File!, @"C:\Users\b", _ => true);

        Assert.DoesNotContain("Foreign", json, StringComparison.Ordinal);
        Assert.Equal("local", Assert.Single(local.ApiOrganizations).Id);
        Assert.Equal("openai-api:local", local.PrimaryAccountId);
        Assert.Equal(70, Assert.Single(local.UsageAlertRules).ThresholdPercent);
        Assert.False(local.IsFloatingPanelProviderVisible("openai-api:local"));
        Assert.All(["openai-api:local", "zai", "claude:claude-1"], id => Assert.False(local.IsShownInRemoteView(id)));
    }

    private static (AppSettings Settings, FakeVault Vault, ApiOrganizationStore Store) Create()
    {
        var settings = new AppSettings();
        var vault = new FakeVault();
        return (settings, vault, new ApiOrganizationStore(settings, vault));
    }

    private sealed class FakeVault : ICredentialVault
    {
        public Dictionary<string, string> Secrets { get; } = [];
        public bool FailWrites { get; set; }
        public bool FailReads { get; set; }
        public bool IgnoreDeletes { get; set; }

        public Task SaveAsync(string key, string secret, CancellationToken cancellationToken)
        {
            if (FailWrites)
            {
                throw new InvalidOperationException("locked");
            }

            Secrets[key] = secret;
            return Task.CompletedTask;
        }

        public Task<string?> LoadAsync(string key, CancellationToken cancellationToken) => FailReads
            ? throw new InvalidOperationException("locked")
            : Task.FromResult(Secrets.GetValueOrDefault(key));

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            if (!IgnoreDeletes)
            {
                Secrets.Remove(key);
            }

            return Task.CompletedTask;
        }
    }
}
