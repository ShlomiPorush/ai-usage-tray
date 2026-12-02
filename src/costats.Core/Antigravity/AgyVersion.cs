using System.Text.RegularExpressions;

namespace costats.Core.Antigravity;

/// <summary>
/// Reads the output of <c>agy --version</c>. An older agy than
/// <see cref="MinimumForUsage"/> does not answer <c>-p /usage</c> itself and
/// would send it to the model as a prompt, so it is never asked.
/// </summary>
public static partial class AgyVersion
{
    public static readonly Version MinimumForUsage = new(1, 1, 11);

    public static bool SupportsUsage(string? versionOutput) =>
        TryParse(versionOutput, out var version) && version >= MinimumForUsage;

    public static bool TryParse(string? versionOutput, out Version version)
    {
        version = new Version();
        if (string.IsNullOrEmpty(versionOutput))
        {
            return false;
        }

        var match = VersionPattern().Match(versionOutput);
        return match.Success && Version.TryParse(match.Value, out version!);
    }

    [GeneratedRegex(@"\b\d{1,9}\.\d{1,9}\.\d{1,9}\b", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex VersionPattern();
}
