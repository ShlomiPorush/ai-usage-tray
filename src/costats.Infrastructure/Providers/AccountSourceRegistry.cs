using costats.Application.Abstractions;
using costats.Application.Pulse;
using costats.Application.Security;
using costats.Application.SessionActivation;
using costats.Application.Settings;
using Microsoft.Extensions.Logging;

namespace costats.Infrastructure.Providers;

public sealed class AccountSourceRegistry : IAccountSourceRegistry
{
    private readonly AppSettings _settings;
    private readonly ICodexAppServerClient _codexClient;
    private readonly ISessionActivationWindowRegistry _windowRegistry;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly ICredentialVault _credentialVault;
    private readonly OpenAiOrganizationClient _openAiClient;
    private readonly IClock _clock;
    private volatile IReadOnlyList<ISignalSource> _current = [];

    public AccountSourceRegistry(
        AppSettings settings,
        ICodexAppServerClient codexClient,
        ISessionActivationWindowRegistry windowRegistry,
        ICredentialVault credentialVault,
        OpenAiOrganizationClient openAiClient,
        IClock clock,
        ILoggerFactory? loggerFactory = null)
    {
        _settings = settings;
        _codexClient = codexClient;
        _windowRegistry = windowRegistry;
        _credentialVault = credentialVault;
        _openAiClient = openAiClient;
        _clock = clock;
        _loggerFactory = loggerFactory;
        Reload();
    }

    public IReadOnlyList<ISignalSource> Current => _current;

    public void Reload()
    {
        var sources = new List<ISignalSource>();
        foreach (var account in _settings.GetEffectiveAccounts())
        {
            var displayName = MonitoredAccountSettings.NormalizeDisplayName(account.DisplayName, account.Id);
            try
            {
                if (account.IsCodex)
                {
                    sources.Add(new CodexAppServerSource(
                        new CodexAccountProfile(
                            account.Id,
                            displayName,
                            account.ConfigDir),
                        _codexClient,
                        _windowRegistry));
                }
                else if (account.IsClaude)
                {
                    sources.Add(new ClaudeSubscriptionSource(
                        new ClaudeAccountProfile(account.Id, displayName, account.ConfigDir),
                        new ClaudeOAuthUsageFetcher(
                            account.ConfigDir,
                            _loggerFactory?.CreateLogger<ClaudeOAuthUsageFetcher>()),
                        _windowRegistry));
                }
            }
            catch (ArgumentException)
            {
                // Invalid id/name from a hand-edited settings file: skip the account
                // instead of taking the whole registry down.
            }
        }

        sources.AddRange(_settings.GetSupportedApiOrganizations()
            .Select(organization => new OpenAiSpendSource(organization, _credentialVault, _openAiClient, _clock)));

        _current = sources;
        _loggerFactory?.CreateLogger<AccountSourceRegistry>().LogDebug(
            "Account sources rebuilt: {Count} account(s) ({Ids})",
            sources.Count,
            string.Join(", ", sources.Select(source => source.Profile.ProviderId)));
    }
}
