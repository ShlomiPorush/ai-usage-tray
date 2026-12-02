using costats.Core.Antigravity;
using Xunit;

namespace costats.Core.Tests.Antigravity;

public sealed class AgyVersionTests
{
    [Theory]
    [InlineData("1.1.11\n")]
    [InlineData("1.4.10\r\n")]
    [InlineData("1.5.22")]
    [InlineData("agy version 2.0.0")]
    public void A_version_that_answers_usage_itself_is_supported(string output)
    {
        Assert.True(AgyVersion.SupportsUsage(output));
    }

    [Theory]
    [InlineData("1.1.10")]
    [InlineData("1.0.8\n")]
    [InlineData("0.9.99")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("flags provided but not defined: -version")]
    [InlineData("1.4")]
    public void An_older_or_unknown_version_is_not_supported(string? output)
    {
        Assert.False(AgyVersion.SupportsUsage(output));
    }
}
