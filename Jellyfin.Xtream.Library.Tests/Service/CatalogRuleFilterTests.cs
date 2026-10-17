using Jellyfin.Xtream.Library.Service;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public class CatalogRuleFilterTests
{
    private static PluginConfiguration CreateConfig() => new()
    {
        EnableLiveTvCatalogRules = true,
        LiveTvCatalogIncludedTags = "DE;AT;CH;SPORT",
        LiveTvCatalogMatchProviderCategories = true,
        LiveTvCatalogMatchChannelPrefixes = true,
        LiveTvCatalogNoMatchBehavior = "Exclude",
    };

    [Fact]
    public void DisabledRulesKeepChannel()
    {
        var config = CreateConfig();
        config.EnableLiveTvCatalogRules = false;

        Assert.True(CatalogRuleFilter.ShouldIncludeChannel(
            "FR - Cinema",
            ["FR | Movies"],
            config));
    }

    [Theory]
    [InlineData("DE - RTL")]
    [InlineData("AT - ORF 1")]
    [InlineData("CH - SRF zwei")]
    public void MatchingCountryPrefixKeepsChannel(string name)
    {
        Assert.True(CatalogRuleFilter.ShouldIncludeChannel(
            name,
            [],
            CreateConfig()));
    }

    [Theory]
    [InlineData("EN | SPORT")]
    [InlineData("FR | Sport")]
    [InlineData("IT | SPORT HD")]
    public void SportCategoryKeepsChannelRegardlessOfCountry(string category)
    {
        Assert.True(CatalogRuleFilter.ShouldIncludeChannel(
            "Generic Channel",
            [category],
            CreateConfig()));
    }

    [Fact]
    public void NonMatchingForeignChannelIsExcluded()
    {
        Assert.False(CatalogRuleFilter.ShouldIncludeChannel(
            "FR - Cinema",
            ["FR | Movies"],
            CreateConfig()));
    }

    [Fact]
    public void ExcludedPrefixWinsOverIncludeTag()
    {
        var config = CreateConfig();
        config.LiveTvCatalogExcludedPrefixes = "DE - Blocked";

        Assert.False(CatalogRuleFilter.ShouldIncludeChannel(
            "DE - Blocked Channel",
            ["DE | General"],
            config));
    }

    [Fact]
    public void ExcludedRegexWinsOverIncludeTag()
    {
        var config = CreateConfig();
        config.LiveTvCatalogExcludedPatterns = @"\bTEST\b";

        Assert.False(CatalogRuleFilter.ShouldIncludeChannel(
            "DE - TEST Channel",
            ["DE | General"],
            config));
    }

    [Fact]
    public void InvalidRegexDoesNotStopFiltering()
    {
        var config = CreateConfig();
        config.LiveTvCatalogExcludedPatterns = "[invalid";

        Assert.True(CatalogRuleFilter.ShouldIncludeChannel(
            "DE - RTL",
            ["DE | General"],
            config));
    }

    [Fact]
    public void EmptyChannelNameIsExcludedWhenRulesEnabled()
    {
        Assert.False(CatalogRuleFilter.ShouldIncludeChannel(
            string.Empty,
            ["DE | General"],
            CreateConfig()));
    }
}
