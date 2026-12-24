using costats.Application.Abstractions;
using costats.Application.Pulse;
using costats.Application.Security;
using costats.Application.Settings;
using costats.Core.Pulse;

namespace costats.Infrastructure.Providers;

public sealed class OpenAiSpendSource(
    ApiOrganizationSettings organization,
    ICredentialVault vault,
    OpenAiOrganizationClient client,
    IClock clock) : ISignalSource
{
    public const string MissingKeyText = "Add the Admin key in Settings > Accounts.";
    public const string RejectedKeyText = "Replace the key in Settings > Accounts. OpenAI did not accept it for reading costs.";
    public const string UnavailableText = "Could not read costs from OpenAI. The app tries again at the next refresh.";
    private const string SuccessText = "OpenAI API";
    private const int KeyIdSuffixLength = 4;

    private readonly Dictionary<string, string?> _keyNames = new(StringComparer.Ordinal);

    internal TimeSpan CostsTimeLimit { get; init; } = TimeSpan.FromSeconds(20);

    internal TimeSpan NamesTimeLimit { get; init; } = TimeSpan.FromSeconds(5);

    public ProviderProfile Profile { get; } = new(
        organization.ProviderId,
        MonitoredAccountSettings.NormalizeDisplayName(organization.DisplayName, ApiOrganizationSettings.OpenAiDefaultName),
        "#10A37F");

    public static (DateTimeOffset Start, DateTimeOffset End) MonthOf(DateTimeOffset now)
    {
        var utc = now.UtcDateTime;
        var start = new DateTimeOffset(utc.Year, utc.Month, 1, 0, 0, 0, TimeSpan.Zero);
        return (start, start.AddMonths(1));
    }

    public async Task<ProviderReading> ReadAsync(CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        string? key;
        try
        {
            key = await vault.LoadAsync(organization.CredentialKey, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Reading(null, UnavailableText, now);
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            return Reading(null, MissingKeyText, now);
        }

        var (start, end) = MonthOf(now);
        decimal? total = null;
        IReadOnlyList<OpenAiCostRow>? rows = null;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            limit.CancelAfter(CostsTimeLimit);
            try
            {
                var totalResult = await client.ReadTotalAsync(key, start, end, limit.Token).ConfigureAwait(false);
                if (totalResult.Status != OpenAiRequestStatus.Success)
                {
                    return Reading(
                        null,
                        totalResult.Status == OpenAiRequestStatus.Rejected ? RejectedKeyText : UnavailableText,
                        now);
                }

                total = totalResult.Value;
                rows = (await client.ReadByKeyAsync(key, start, end, limit.Token).ConfigureAwait(false)).Value;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (total is null)
                {
                    return Reading(null, UnavailableText, now);
                }
            }
        }

        var byKey = rows is null ? null : await NameKeysAsync(key, rows, cancellationToken).ConfigureAwait(false);
        var spend = new MonthlySpend(total.Value, organization.MonthlyBudgetUsd, start, end, byKey);
        return Reading(spend.ToUsagePulse(Profile.ProviderId, now), SuccessText, now);
    }

    private async Task<IReadOnlyList<ApiKeySpend>> NameKeysAsync(
        string key, IReadOnlyList<OpenAiCostRow> rows, CancellationToken cancellationToken)
    {
        var keys = rows
            .GroupBy(row => (row.KeyId, row.ProjectId))
            .Select(group => (
                group.Key.KeyId,
                group.Key.ProjectId,
                ProjectName: group.Select(row => row.ProjectName).FirstOrDefault(name => name is not null),
                AmountUsd: group.Sum(row => row.AmountUsd)))
            .Where(item => item.AmountUsd != 0)
            .OrderByDescending(item => item.AmountUsd)
            .ToList();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(NamesTimeLimit);
        try
        {
            foreach (var (keyId, projectId, _, _) in keys)
            {
                if (keyId is null || projectId is null || _keyNames.ContainsKey(keyId))
                {
                    continue;
                }

                var name = await client.ReadKeyNameAsync(key, projectId, keyId, limit.Token).ConfigureAwait(false);
                if (name.Status is OpenAiRequestStatus.Rejected or OpenAiRequestStatus.RateLimited)
                {
                    break;
                }

                if (name.Status is OpenAiRequestStatus.Success or OpenAiRequestStatus.NotFound)
                {
                    _keyNames[keyId] = name.Value;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }

        return keys.Select(item => new ApiKeySpend(
            item.KeyId is null ? null : _keyNames.GetValueOrDefault(item.KeyId),
            item.KeyId is { } id ? id[^Math.Min(KeyIdSuffixLength, id.Length)..] : null,
            item.ProjectName,
            item.AmountUsd)).ToList();
    }

    private ProviderReading Reading(UsagePulse? usage, string status, DateTimeOffset now) => new(
        usage,
        new IdentityCard(Profile.ProviderId, Profile.DisplayName, null, null, null, null),
        status,
        now,
        usage is null ? ReadingConfidence.Low : ReadingConfidence.High,
        ReadingSource.Api);
}
