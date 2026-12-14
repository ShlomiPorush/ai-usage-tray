using CommunityToolkit.Mvvm.ComponentModel;
using costats.Application.Settings;

namespace costats.App.ViewModels;

public sealed partial class SessionAutoStartAccountViewModel : ObservableObject
{
    private readonly MonitoredAccountSettings _account;
    private readonly Action _saveSettings;

    public SessionAutoStartAccountViewModel(
        MonitoredAccountSettings account,
        string label,
        string? description,
        string? folder,
        Action saveSettings)
    {
        _account = account;
        _saveSettings = saveSettings;
        Label = label;
        Description = description;
        Folder = folder;
        isEnabled = account.AutoStartFiveHourWindow;
    }

    public string Label { get; }

    public string? Description { get; }

    public bool HasDescription => Description is not null;

    public string? Folder { get; }

    public bool HasFolder => Folder is not null;

    public string AccessibleName => Folder is null ? Label : $"{Label}, {Folder}";

    [ObservableProperty]
    private bool isEnabled;

    partial void OnIsEnabledChanged(bool value)
    {
        _account.AutoStartFiveHourWindow = value;
        _saveSettings();
    }
}

public sealed record SessionAutoStartGroupViewModel(
    string Title,
    string Description,
    IReadOnlyList<SessionAutoStartAccountViewModel> Accounts)
{
    public bool HasAccounts => Accounts.Count > 0;

    public bool ShowsAccountNames => Accounts.Count > 1;

    public static SessionAutoStartGroupViewModel Create(
        string title,
        string description,
        IReadOnlyList<MonitoredAccountSettings> accounts,
        Action saveSettings)
    {
        var single = accounts.Count == 1;
        return new SessionAutoStartGroupViewModel(
            title,
            description,
            accounts
                .Select(account => new SessionAutoStartAccountViewModel(
                    account,
                    single ? title : MonitoredAccountSettings.NormalizeDisplayName(account.DisplayName, account.Id),
                    single ? description : null,
                    single ? null : account.ConfigDir,
                    saveSettings))
                .ToList());
    }
}
