// Copyright (C) 2024  Roland Breitschaft

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.

// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System.IO;
using System.Xml.Serialization;
using FluentAssertions;
using Jellyfin.Xtream.Library.Configuration;
using Jellyfin.Xtream.Library.Service;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using InternalLiveChannelLanguage = Jellyfin.Xtream.Library.Service.Models.LiveChannelClassification.LiveChannelLanguage;
using InternalUnknownBehavior = Jellyfin.Xtream.Library.Service.Models.LiveChannelRulePolicyConfig.UnknownLanguageBehavior;

namespace Jellyfin.Xtream.Library.Tests;

public class PluginConfigurationTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(24, 24)]
    [InlineData(8760, 8760)]
    [InlineData(8761, 8760)]
    [InlineData(int.MaxValue, 8760)]
    [InlineData(1000000000, 8760)]
    [InlineData(0, 1)]
    [InlineData(-1, 1)]
    public void ExternalXmltvRefreshInterval_IsClampedForRuntimeAndValidation(int configured, int expected)
    {
        var source = new ExternalXmltvSource { RefreshIntervalHours = configured };
        source.GetRefreshInterval(NullLogger.Instance).TotalHours.Should().Be(expected);

        var config = new PluginConfiguration { ExternalXmltvSources = [source] };
        config.Validate();
        source.RefreshIntervalHours.Should().Be(expected);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(24)]
    [InlineData(8760)]
    public void ExternalXmltvRefreshInterval_RoundTripsValidValues(int hours)
    {
        var config = new PluginConfiguration
        {
            ExternalXmltvSources = [new ExternalXmltvSource { RefreshIntervalHours = hours }],
        };

        XmlRoundtrip(config).ExternalXmltvSources.Should().ContainSingle()
            .Which.RefreshIntervalHours.Should().Be(hours);
    }

    [Fact]
    public void ProviderConfig_OneStreamPerVersionLabel_DefaultsFalse()
    {
        new ProviderConfig().OneStreamPerVersionLabel.Should().BeFalse();
    }

    // =====================
    // ProviderConfig validation (per-provider fields)
    // =====================

    [Fact]
    public void ProviderConfig_Validate_ClampsSyncParallelism_ToValidRange()
    {
        var provider = new ProviderConfig { SyncParallelism = 50 };
        provider.Validate();
        provider.SyncParallelism.Should().Be(20);
    }

    [Fact]
    public void ProviderConfig_Validate_ClampsSyncParallelism_ToMinimumOne()
    {
        var provider = new ProviderConfig { SyncParallelism = 0 };
        provider.Validate();
        provider.SyncParallelism.Should().Be(1);
    }

    [Fact]
    public void ProviderConfig_Validate_ClampsOrphanSafetyThreshold_ToValidRange()
    {
        var p1 = new ProviderConfig { OrphanSafetyThreshold = 1.5 };
        var p2 = new ProviderConfig { OrphanSafetyThreshold = -0.1 };
        p1.Validate();
        p2.Validate();
        p1.OrphanSafetyThreshold.Should().Be(1.0);
        p2.OrphanSafetyThreshold.Should().Be(0.0);
    }

    [Fact]
    public void ProviderConfig_Validate_ClampsRequestDelayMs_ToNonNegative()
    {
        var provider = new ProviderConfig { RequestDelayMs = -100 };
        provider.Validate();
        provider.RequestDelayMs.Should().Be(0);
    }

    [Fact]
    public void ProviderConfig_TimeoutSeconds_DefaultsTo300()
    {
        new ProviderConfig().TimeoutSeconds.Should().Be(300);
    }

    [Fact]
    public void ProviderConfig_Validate_ClampsTimeoutSeconds_ToValidRange()
    {
        // Providers with very large catalogs need a generous ceiling, so the upper bound
        // is an hour rather than something tidy.
        var tooLow = new ProviderConfig { TimeoutSeconds = 2 };
        var tooHigh = new ProviderConfig { TimeoutSeconds = 99999 };
        tooLow.Validate();
        tooHigh.Validate();
        tooLow.TimeoutSeconds.Should().Be(10);
        tooHigh.TimeoutSeconds.Should().Be(3600);
    }

    [Fact]
    public void ProviderConfig_Validate_ClampsCategoryBatchSize_ToValidRange()
    {
        var provider = new ProviderConfig { CategoryBatchSize = 150 };
        provider.Validate();
        provider.CategoryBatchSize.Should().Be(100);
    }

    [Fact]
    public void ProviderConfig_Validate_ClampsFullSyncIntervalDays_ToValidRange()
    {
        var pLow = new ProviderConfig { FullSyncIntervalDays = 0 };
        var pHigh = new ProviderConfig { FullSyncIntervalDays = 60 };
        pLow.Validate();
        pHigh.Validate();
        pLow.FullSyncIntervalDays.Should().Be(1);
        pHigh.FullSyncIntervalDays.Should().Be(30);
    }

    [Fact]
    public void ProviderConfig_DefaultValues_AreReasonable()
    {
        var provider = new ProviderConfig();
        provider.Validate();
        provider.SyncParallelism.Should().Be(10);
        provider.OrphanSafetyThreshold.Should().Be(0.20);
        provider.RequestDelayMs.Should().Be(50);
        provider.MaxRetries.Should().Be(3);
        provider.RetryDelayMs.Should().Be(1000);
        provider.EnableIncrementalSync.Should().BeTrue();
        provider.FullSyncIntervalDays.Should().Be(7);
    }

    [Fact]
    public void ProviderConfig_FallbackToYearlessLookup_DefaultIsFalse()
    {
        var provider = new ProviderConfig();
        provider.FallbackToYearlessLookup.Should().BeFalse();
    }

    [Fact]
    public void ProviderConfig_ExclusionArrays_DefaultToEmpty()
    {
        var provider = new ProviderConfig();
        provider.ExcludedVodStreamIds.Should().BeEmpty();
        provider.ExcludedSeriesIds.Should().BeEmpty();
    }

    // =====================
    // PluginConfiguration validation (global fields)
    // =====================

    [Fact]
    public void Validate_ClampsMetadataParallelism_ToValidRange()
    {
        var config = new PluginConfiguration { MetadataParallelism = 15 };
        config.Validate();
        config.MetadataParallelism.Should().Be(10);
    }

    [Fact]
    public void Validate_ClampsDailySchedule_ToValidTimeRange()
    {
        var config = new PluginConfiguration { SyncDailyHour = 25, SyncDailyMinute = 70 };
        config.Validate();
        config.SyncDailyHour.Should().Be(23);
        config.SyncDailyMinute.Should().Be(59);
    }

    [Fact]
    public void Validate_GlobalDefaultValues_AreReasonable()
    {
        var config = new PluginConfiguration();
        config.Validate();
        config.MetadataParallelism.Should().Be(3);
        config.SyncIntervalMinutes.Should().Be(60);
        config.EnableMetadataLookup.Should().BeTrue();
    }

    [Fact]
    public void Validate_ClampsM3UCacheMinutesToOne()
    {
        var config = new PluginConfiguration { M3UCacheMinutes = 0 };

        config.Validate();

        config.M3UCacheMinutes.Should().Be(1);
    }

    [Fact]
    public void Validate_DelegatesToEachProvider()
    {
        var config = new PluginConfiguration();
        config.Providers.Add(new ProviderConfig { SyncParallelism = 999 });
        config.Validate();
        config.Providers[0].SyncParallelism.Should().Be(20);
    }

    [Fact]
    public void Validate_DetectsDuplicateLibraryPaths()
    {
        var config = new PluginConfiguration();
        config.Providers.Add(new ProviderConfig { BaseUrl = "http://p1.com", LibraryPath = "/shared" });
        config.Providers.Add(new ProviderConfig { BaseUrl = "http://p2.com", LibraryPath = "/shared" });
        config.Validate();
        config.HasDuplicateLibraryPaths.Should().BeTrue();
    }

    [Theory]
    [InlineData("/media", "/media/")]
    [InlineData("/media/", "/media//")]
    [InlineData("/media", " /MEDIA ")]
    [InlineData("C:\\media", "C:\\media\\")]
    public void Validate_DuplicateLibraryPaths_IgnoresSeparatorsCaseAndWhitespace(string first, string second)
    {
        var config = new PluginConfiguration();
        config.Providers.Add(new ProviderConfig { BaseUrl = "http://p1.com", LibraryPath = first });
        config.Providers.Add(new ProviderConfig { BaseUrl = "http://p2.com", LibraryPath = second });
        config.Validate();
        config.HasDuplicateLibraryPaths.Should().BeTrue();
    }

    [Fact]
    public void Validate_BlankLibraryPaths_AreNotDuplicates()
    {
        var config = new PluginConfiguration();
        config.Providers.Add(new ProviderConfig { BaseUrl = "http://p1.com", LibraryPath = string.Empty });
        config.Providers.Add(new ProviderConfig { BaseUrl = "http://p2.com", LibraryPath = "  " });
        config.Validate();
        config.HasDuplicateLibraryPaths.Should().BeFalse();
    }

    [Theory]
    [InlineData("/media", "/media")]
    [InlineData("/media/", "/media")]
    [InlineData("  /media//  ", "/media")]
    [InlineData("/", "/")]
    [InlineData("C:\\media\\", "C:\\media")]
    [InlineData("  ", "")]
    public void EffectiveLibraryPath_DropsWhitespaceAndTrailingSeparators(string configured, string expected)
        => new ProviderConfig { LibraryPath = configured }.EffectiveLibraryPath.Should().Be(expected);

    [Fact]
    public void Validate_NoDuplicateLibraryPaths_WhenPathsDistinct()
    {
        var config = new PluginConfiguration();
        config.Providers.Add(new ProviderConfig { BaseUrl = "http://p1.com", LibraryPath = "/lib1" });
        config.Providers.Add(new ProviderConfig { BaseUrl = "http://p2.com", LibraryPath = "/lib2" });
        config.Validate();
        config.HasDuplicateLibraryPaths.Should().BeFalse();
    }

    [Fact]
    public void GetLiveTvProvider_ReturnsFirstProviderWithBaseUrl()
    {
        var config = new PluginConfiguration();
        config.Providers.Add(new ProviderConfig { BaseUrl = string.Empty });
        config.Providers.Add(new ProviderConfig { BaseUrl = "http://provider2.com" });
        var liveTvProvider = config.GetLiveTvProvider();
        liveTvProvider.Should().NotBeNull();
        liveTvProvider!.BaseUrl.Should().Be("http://provider2.com");
    }

    [Fact]
    public void GetLiveTvProvider_ReturnsNull_WhenNoProviders()
    {
        var config = new PluginConfiguration();
        config.GetLiveTvProvider().Should().BeNull();
    }

    // =====================
    // XML deserialization of legacy single-provider config (Phase 5 migration source)
    // .NET's XmlSerializer silently skips [Obsolete] properties on deserialization,
    // so legacy fields must NOT carry that attribute or migration breaks.
    // =====================

    [Fact]
    public void XmlDeserialize_LegacyV131Schema_PopulatesLegacyFields()
    {
        const string legacyXml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<PluginConfiguration xmlns:xsi=""http://www.w3.org/2001/XMLSchema-instance"" xmlns:xsd=""http://www.w3.org/2001/XMLSchema"">
  <BaseUrl>http://provider.example:8080</BaseUrl>
  <Username>alice</Username>
  <Password>secret</Password>
  <LibraryPath>/config/xtream-library</LibraryPath>
  <SyncMovies>true</SyncMovies>
  <SyncSeries>true</SyncSeries>
  <SelectedVodCategoryIds />
  <SelectedSeriesCategoryIds />
  <EnableDispatcharrMode>true</EnableDispatcharrMode>
  <DispatcharrApiUser>alice</DispatcharrApiUser>
  <DispatcharrApiPass>dispatcharr-pass</DispatcharrApiPass>
</PluginConfiguration>";

        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        using var reader = new StringReader(legacyXml);
        var config = (PluginConfiguration)serializer.Deserialize(reader)!;

        config.BaseUrl.Should().Be("http://provider.example:8080");
        config.Username.Should().Be("alice");
        config.Password.Should().Be("secret");
        config.LibraryPath.Should().Be("/config/xtream-library");
        config.DispatcharrApiUser.Should().Be("alice");
        config.DispatcharrApiPass.Should().Be("dispatcharr-pass");
        config.EnableDispatcharrMode.Should().BeTrue();
        config.SelectedVodCategoryIds.Should().BeEmpty();
        config.SelectedSeriesCategoryIds.Should().BeEmpty();
        config.Providers.Should().BeEmpty("the v1.31 schema predates the Providers collection");
    }

    [Fact]
    public void XmlRoundtrip_DefaultConfig_DeserializesWithoutError()
    {
        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        var original = new PluginConfiguration();

        using var writer = new StringWriter();
        serializer.Serialize(writer, original);
        using var reader = new StringReader(writer.ToString());
        var roundtripped = (PluginConfiguration)serializer.Deserialize(reader)!;

        roundtripped.Providers.Should().BeEmpty();
        roundtripped.SelectedLiveCategoryIds.Should().BeEmpty();
        roundtripped.BaseUrl.Should().BeEmpty();
    }

    [Fact]
    public void LiveChannelRules_DefaultValues_AreBackwardCompatible()
    {
        var config = new PluginConfiguration();

        config.EnableLiveChannelRules.Should().BeFalse();
        config.PreferredLiveLanguages.Should().Equal(LiveChannelLanguagePreference.DE);
        config.SportExceptionLanguages.Should().Equal(
            LiveChannelLanguagePreference.DE,
            LiveChannelLanguagePreference.EN,
            LiveChannelLanguagePreference.FR,
            LiveChannelLanguagePreference.IT);
        config.UnknownLiveChannelBehavior.Should().Be(LiveChannelUnknownBehavior.Keep);
    }

    [Fact]
    public void LiveChannelRules_DefaultLanguageArrays_AreIndependentPerInstance()
    {
        var first = new PluginConfiguration();
        var second = new PluginConfiguration();

        first.PreferredLiveLanguages[0] = LiveChannelLanguagePreference.EN;
        first.SportExceptionLanguages[0] = LiveChannelLanguagePreference.IT;

        second.PreferredLiveLanguages.Should().Equal(LiveChannelLanguagePreference.DE);
        second.SportExceptionLanguages.Should().Equal(
            LiveChannelLanguagePreference.DE,
            LiveChannelLanguagePreference.EN,
            LiveChannelLanguagePreference.FR,
            LiveChannelLanguagePreference.IT);
    }

    [Fact]
    public void LiveChannelRules_NullArrays_UseDefaultsAndEmptyArraysStayEmpty()
    {
        var nullConfig = new PluginConfiguration
        {
            PreferredLiveLanguages = null!,
            SportExceptionLanguages = null!,
        };
        var emptyConfig = new PluginConfiguration
        {
            PreferredLiveLanguages = [],
            SportExceptionLanguages = [],
        };

        nullConfig.Validate();
        emptyConfig.Validate();

        nullConfig.PreferredLiveLanguages.Should().Equal(LiveChannelLanguagePreference.DE);
        nullConfig.SportExceptionLanguages.Should().Equal(
            LiveChannelLanguagePreference.DE,
            LiveChannelLanguagePreference.EN,
            LiveChannelLanguagePreference.FR,
            LiveChannelLanguagePreference.IT);
        emptyConfig.PreferredLiveLanguages.Should().BeEmpty();
        emptyConfig.SportExceptionLanguages.Should().BeEmpty();
    }

    [Fact]
    public void LiveChannelRules_ValidateIsIdempotent()
    {
        var config = new PluginConfiguration
        {
            LiveChannelMode = LiveChannelSelectionMode.Custom,
            SelectedLiveCategoryIds = [10, 20],
            ExcludedLiveStreamIds = [31],
            IncludeAdultChannels = true,
            PreferredLiveLanguages =
            [
                LiveChannelLanguagePreference.IT,
                LiveChannelLanguagePreference.DE,
                LiveChannelLanguagePreference.DE,
                (LiveChannelLanguagePreference)999,
            ],
            SportExceptionLanguages = [],
            UnknownLiveChannelBehavior = (LiveChannelUnknownBehavior)999,
        };

        config.Validate();
        var preferredAfterFirst = config.PreferredLiveLanguages;
        var sportAfterFirst = config.SportExceptionLanguages;
        config.Validate();
        config.Validate();

        config.PreferredLiveLanguages.Should().Equal(
            LiveChannelLanguagePreference.DE,
            LiveChannelLanguagePreference.IT);
        config.SportExceptionLanguages.Should().BeEmpty();
        config.UnknownLiveChannelBehavior.Should().Be(LiveChannelUnknownBehavior.Keep);
        config.PreferredLiveLanguages.Should().Equal(preferredAfterFirst);
        config.SportExceptionLanguages.Should().Equal(sportAfterFirst);
        config.LiveChannelMode.Should().Be(LiveChannelSelectionMode.Custom);
        config.SelectedLiveCategoryIds.Should().Equal(10, 20);
        config.ExcludedLiveStreamIds.Should().Equal(31);
        config.IncludeAdultChannels.Should().BeTrue();
    }

    [Fact]
    public void LiveChannelRules_XmlRoundtrip_PreservesSettings()
    {
        var original = new PluginConfiguration
        {
            EnableLiveChannelRules = true,
            PreferredLiveLanguages =
            [
                LiveChannelLanguagePreference.DE,
                LiveChannelLanguagePreference.FR,
            ],
            SportExceptionLanguages =
            [
                LiveChannelLanguagePreference.EN,
                LiveChannelLanguagePreference.IT,
            ],
            UnknownLiveChannelBehavior = LiveChannelUnknownBehavior.Exclude,
        };

        var roundtripped = XmlRoundtrip(original);

        roundtripped.EnableLiveChannelRules.Should().BeTrue();
        roundtripped.PreferredLiveLanguages.Should().Equal(
            LiveChannelLanguagePreference.DE,
            LiveChannelLanguagePreference.FR);
        roundtripped.SportExceptionLanguages.Should().Equal(
            LiveChannelLanguagePreference.EN,
            LiveChannelLanguagePreference.IT);
        roundtripped.UnknownLiveChannelBehavior.Should().Be(LiveChannelUnknownBehavior.Exclude);
    }

    [Fact]
    public void LiveChannelRules_XmlRoundtrip_PreservesExplicitEmptyArrays()
    {
        var original = new PluginConfiguration
        {
            PreferredLiveLanguages = [],
            SportExceptionLanguages = [],
        };

        var roundtripped = XmlRoundtrip(original);

        roundtripped.PreferredLiveLanguages.Should().NotBeNull();
        roundtripped.PreferredLiveLanguages.Should().BeEmpty();
        roundtripped.SportExceptionLanguages.Should().NotBeNull();
        roundtripped.SportExceptionLanguages.Should().BeEmpty();
    }

    [Fact]
    public void LiveChannelRules_OldXmlWithoutRulePropertiesRetainsDefaultsAndExistingLiveTvValues()
    {
        const string xml = """
            <PluginConfiguration>
              <LiveChannelMode>Custom</LiveChannelMode>
              <SelectedLiveCategoryIds>
                <int>10</int>
                <int>20</int>
              </SelectedLiveCategoryIds>
              <ExcludedLiveStreamIds>
                <int>31</int>
              </ExcludedLiveStreamIds>
              <IncludeAdultChannels>true</IncludeAdultChannels>
            </PluginConfiguration>
            """;

        var config = DeserializePluginConfiguration(xml);
        config.Validate();

        config.EnableLiveChannelRules.Should().BeFalse();
        config.PreferredLiveLanguages.Should().Equal(LiveChannelLanguagePreference.DE);
        config.SportExceptionLanguages.Should().Equal(
            LiveChannelLanguagePreference.DE,
            LiveChannelLanguagePreference.EN,
            LiveChannelLanguagePreference.FR,
            LiveChannelLanguagePreference.IT);
        config.UnknownLiveChannelBehavior.Should().Be(LiveChannelUnknownBehavior.Keep);
        config.LiveChannelMode.Should().Be(LiveChannelSelectionMode.Custom);
        config.SelectedLiveCategoryIds.Should().Equal(10, 20);
        config.ExcludedLiveStreamIds.Should().Equal(31);
        config.IncludeAdultChannels.Should().BeTrue();
    }

    [Fact]
    public void LiveChannelRules_ValidateCanonicalizesAndRemovesInvalidLanguageValues()
    {
        var config = new PluginConfiguration
        {
            PreferredLiveLanguages =
            [
                LiveChannelLanguagePreference.IT,
                LiveChannelLanguagePreference.DE,
                LiveChannelLanguagePreference.EN,
                LiveChannelLanguagePreference.DE,
                (LiveChannelLanguagePreference)(-1),
                (LiveChannelLanguagePreference)999,
            ],
            SportExceptionLanguages =
            [
                LiveChannelLanguagePreference.IT,
                LiveChannelLanguagePreference.EN,
                LiveChannelLanguagePreference.IT,
                (LiveChannelLanguagePreference)(-1),
                LiveChannelLanguagePreference.DE,
                LiveChannelLanguagePreference.FR,
                (LiveChannelLanguagePreference)999,
            ],
        };

        config.Validate();

        config.PreferredLiveLanguages.Should().Equal(
            LiveChannelLanguagePreference.DE,
            LiveChannelLanguagePreference.EN,
            LiveChannelLanguagePreference.IT);
        config.SportExceptionLanguages.Should().Equal(
            LiveChannelLanguagePreference.DE,
            LiveChannelLanguagePreference.EN,
            LiveChannelLanguagePreference.FR,
            LiveChannelLanguagePreference.IT);
    }

    [Fact]
    public void LiveChannelRules_ValidatePreservesExplicitEmptyLanguageArrays()
    {
        var config = new PluginConfiguration
        {
            PreferredLiveLanguages = [],
            SportExceptionLanguages = [],
        };

        config.Validate();

        config.PreferredLiveLanguages.Should().BeEmpty();
        config.SportExceptionLanguages.Should().BeEmpty();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(999)]
    public void LiveChannelRules_ValidateFallsBackToKeepForInvalidUnknownBehavior(int value)
    {
        var config = new PluginConfiguration
        {
            UnknownLiveChannelBehavior = (LiveChannelUnknownBehavior)value,
        };

        config.Validate();

        config.UnknownLiveChannelBehavior.Should().Be(LiveChannelUnknownBehavior.Keep);
    }

    [Theory]
    [InlineData("<UnknownLiveChannelBehavior>UnknownValue</UnknownLiveChannelBehavior>")]
    [InlineData(
        "<PreferredLiveLanguages><LiveChannelLanguagePreference>UnknownValue</LiveChannelLanguagePreference></PreferredLiveLanguages>")]
    public void XmlDeserialize_InvalidLiveChannelEnumName_ThrowsBeforeValidation(string rulePropertyXml)
    {
        var xml = $"<PluginConfiguration>{rulePropertyXml}</PluginConfiguration>";

        Action act = () => DeserializePluginConfiguration(xml);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void LiveChannelRuleConfigurationMapper_MapsDisabledDefaults()
    {
        var mapped = LiveChannelRuleConfigurationMapper.Map(new PluginConfiguration());

        mapped.Enabled.Should().BeFalse();
        mapped.IncludeAdultChannels.Should().BeFalse();
        mapped.PreferredLanguages.Should().Equal(InternalLiveChannelLanguage.DE);
        mapped.SportExceptionLanguages.Should().Equal(
            InternalLiveChannelLanguage.DE,
            InternalLiveChannelLanguage.EN,
            InternalLiveChannelLanguage.FR,
            InternalLiveChannelLanguage.IT);
        mapped.UnknownBehavior.Should().Be(InternalUnknownBehavior.Keep);
    }

    [Fact]
    public void LiveChannelRuleConfigurationMapper_MapsEnabledSettingsExplicitly()
    {
        var config = new PluginConfiguration
        {
            EnableLiveChannelRules = true,
            IncludeAdultChannels = true,
            PreferredLiveLanguages =
            [
                LiveChannelLanguagePreference.IT,
                LiveChannelLanguagePreference.DE,
            ],
            SportExceptionLanguages =
            [
                LiveChannelLanguagePreference.FR,
                LiveChannelLanguagePreference.EN,
            ],
            UnknownLiveChannelBehavior = LiveChannelUnknownBehavior.Exclude,
        };

        var mapped = LiveChannelRuleConfigurationMapper.Map(config);

        mapped.Enabled.Should().BeTrue();
        mapped.IncludeAdultChannels.Should().BeTrue();
        mapped.PreferredLanguages.Should().Equal(
            InternalLiveChannelLanguage.DE,
            InternalLiveChannelLanguage.IT);
        mapped.SportExceptionLanguages.Should().Equal(
            InternalLiveChannelLanguage.EN,
            InternalLiveChannelLanguage.FR);
        mapped.UnknownBehavior.Should().Be(InternalUnknownBehavior.Exclude);
    }

    [Fact]
    public void LiveChannelRuleConfigurationMapper_PreservesEmptyAndFiltersInvalidValues()
    {
        var config = new PluginConfiguration
        {
            PreferredLiveLanguages = [],
            SportExceptionLanguages =
            [
                (LiveChannelLanguagePreference)(-1),
                LiveChannelLanguagePreference.FR,
                (LiveChannelLanguagePreference)999,
            ],
            UnknownLiveChannelBehavior = (LiveChannelUnknownBehavior)999,
        };

        var mapped = LiveChannelRuleConfigurationMapper.Map(config);

        mapped.PreferredLanguages.Should().BeEmpty();
        mapped.SportExceptionLanguages.Should().Equal(InternalLiveChannelLanguage.FR);
        mapped.UnknownBehavior.Should().Be(InternalUnknownBehavior.Keep);
    }

    [Fact]
    public void LiveChannelRuleConfigurationMapper_TreatsNullArraysAsDefaultsAndPreservesPersistedSettings()
    {
        var config = new PluginConfiguration
        {
            PreferredLiveLanguages = null!,
            SportExceptionLanguages = null!,
        };

        var mapped = LiveChannelRuleConfigurationMapper.Map(config);

        mapped.PreferredLanguages.Should().Equal(InternalLiveChannelLanguage.DE);
        mapped.SportExceptionLanguages.Should().Equal(
            InternalLiveChannelLanguage.DE,
            InternalLiveChannelLanguage.EN,
            InternalLiveChannelLanguage.FR,
            InternalLiveChannelLanguage.IT);
        config.PreferredLiveLanguages.Should().BeNull();
        config.SportExceptionLanguages.Should().BeNull();
    }

    [Fact]
    public void LiveChannelRuleConfigurationMapper_MapNullConfigurationThrowsArgumentNullException()
    {
        Action act = () => LiveChannelRuleConfigurationMapper.Map(null!);

        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("configuration");
    }

    [Fact]
    public void LiveChannelRuleConfigurationMapper_SourceArrayMutationDoesNotAlterEffectivePolicy()
    {
        var preferred = new[]
        {
            LiveChannelLanguagePreference.DE,
            LiveChannelLanguagePreference.FR,
        };
        var sportExceptions = new[]
        {
            LiveChannelLanguagePreference.EN,
            LiveChannelLanguagePreference.IT,
        };
        var config = new PluginConfiguration
        {
            PreferredLiveLanguages = preferred,
            SportExceptionLanguages = sportExceptions,
        };

        var mapped = LiveChannelRuleConfigurationMapper.Map(config);

        preferred[0] = LiveChannelLanguagePreference.IT;
        sportExceptions[0] = LiveChannelLanguagePreference.DE;

        mapped.PreferredLanguages.Should().Equal(
            InternalLiveChannelLanguage.DE,
            InternalLiveChannelLanguage.FR);
        mapped.SportExceptionLanguages.Should().Equal(
            InternalLiveChannelLanguage.EN,
            InternalLiveChannelLanguage.IT);
        Action preferredMutation = () => ((IList<InternalLiveChannelLanguage>)
            mapped.PreferredLanguages)[0] = InternalLiveChannelLanguage.IT;
        preferredMutation.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void LiveChannelRuleConfigurationMapper_NonNullArraysDoNotMutatePersistedConfiguration()
    {
        var preferred = new[]
        {
            LiveChannelLanguagePreference.FR,
            LiveChannelLanguagePreference.DE,
            LiveChannelLanguagePreference.FR,
        };
        var sportExceptions = new[]
        {
            LiveChannelLanguagePreference.IT,
            LiveChannelLanguagePreference.EN,
            LiveChannelLanguagePreference.IT,
        };
        var config = new PluginConfiguration
        {
            EnableLiveChannelRules = true,
            IncludeAdultChannels = true,
            PreferredLiveLanguages = preferred,
            SportExceptionLanguages = sportExceptions,
            UnknownLiveChannelBehavior = LiveChannelUnknownBehavior.Exclude,
        };

        var preferredReference = config.PreferredLiveLanguages;
        var sportReference = config.SportExceptionLanguages;

        var mapped = LiveChannelRuleConfigurationMapper.Map(config);

        config.PreferredLiveLanguages.Should().BeSameAs(preferredReference);
        config.SportExceptionLanguages.Should().BeSameAs(sportReference);
        config.PreferredLiveLanguages.Should().Equal(
            LiveChannelLanguagePreference.FR,
            LiveChannelLanguagePreference.DE,
            LiveChannelLanguagePreference.FR);
        config.SportExceptionLanguages.Should().Equal(
            LiveChannelLanguagePreference.IT,
            LiveChannelLanguagePreference.EN,
            LiveChannelLanguagePreference.IT);
        config.EnableLiveChannelRules.Should().BeTrue();
        config.IncludeAdultChannels.Should().BeTrue();
        config.UnknownLiveChannelBehavior.Should().Be(LiveChannelUnknownBehavior.Exclude);
        mapped.PreferredLanguages.Should().Equal(
            InternalLiveChannelLanguage.DE,
            InternalLiveChannelLanguage.FR);
        mapped.SportExceptionLanguages.Should().Equal(
            InternalLiveChannelLanguage.EN,
            InternalLiveChannelLanguage.IT);
    }

    private static PluginConfiguration XmlRoundtrip(PluginConfiguration configuration)
    {
        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        using var writer = new StringWriter();
        serializer.Serialize(writer, configuration);
        return DeserializePluginConfiguration(writer.ToString());
    }

    private static PluginConfiguration DeserializePluginConfiguration(string xml)
    {
        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        using var reader = new StringReader(xml);
        return (PluginConfiguration)serializer.Deserialize(reader)!;
    }

    // =====================
    // LiveChannelMode migration
    // =====================

    [Fact]
    public void ShouldMigrateToCustomMode_PreOverhaulConfigWithSelectedCategories_Migrates()
    {
        // Existing user upgraded from pre-v1.35: LiveChannelMode defaults to IncludeAll
        // (the field didn't exist before), but SelectedLiveCategoryIds is populated.
        // Must promote to Custom to preserve their selection behavior.
        var shouldMigrate = PluginConfiguration.ShouldMigrateToCustomMode(
            LiveChannelSelectionMode.IncludeAll,
            selectedCategoryCount: 3,
            excludedStreamCount: 0);

        shouldMigrate.Should().BeTrue();
    }

    [Fact]
    public void ShouldMigrateToCustomMode_PreOverhaulConfigWithExcludedStreamsOnly_Migrates()
    {
        // Some configs only have per-channel exclusions but no category selection — still
        // counts as user intent for selective sync, so migrate to Custom.
        var shouldMigrate = PluginConfiguration.ShouldMigrateToCustomMode(
            LiveChannelSelectionMode.IncludeAll,
            selectedCategoryCount: 0,
            excludedStreamCount: 17);

        shouldMigrate.Should().BeTrue();
    }

    [Fact]
    public void ShouldMigrateToCustomMode_FreshConfigWithNoState_DoesNotMigrate()
    {
        // New install: no state, default IncludeAll. Leave it alone.
        var shouldMigrate = PluginConfiguration.ShouldMigrateToCustomMode(
            LiveChannelSelectionMode.IncludeAll,
            selectedCategoryCount: 0,
            excludedStreamCount: 0);

        shouldMigrate.Should().BeFalse();
    }

    [Fact]
    public void ShouldMigrateToCustomMode_AlreadyCustomMode_DoesNotMigrate()
    {
        // Idempotency: once migrated, the guard skips on subsequent startups regardless of
        // selection state changes.
        PluginConfiguration.ShouldMigrateToCustomMode(LiveChannelSelectionMode.Custom, 0, 0).Should().BeFalse();
        PluginConfiguration.ShouldMigrateToCustomMode(LiveChannelSelectionMode.Custom, 5, 10).Should().BeFalse();
    }

    [Fact]
    public void LiveChannelMode_DefaultIsIncludeAll()
    {
        var config = new PluginConfiguration();
        config.LiveChannelMode.Should().Be(LiveChannelSelectionMode.IncludeAll);
    }

    [Fact]
    public void LiveChannelMode_RoundTripsThroughXmlSerialization()
    {
        var original = new PluginConfiguration { LiveChannelMode = LiveChannelSelectionMode.Custom };
        var serializer = new XmlSerializer(typeof(PluginConfiguration));

        using var writer = new StringWriter();
        serializer.Serialize(writer, original);
        using var reader = new StringReader(writer.ToString());
        var roundtripped = (PluginConfiguration)serializer.Deserialize(reader)!;

        roundtripped.LiveChannelMode.Should().Be(LiveChannelSelectionMode.Custom);
    }

    [Fact]
    public void LiveChannelMode_ExcludeSelectedRoundTripsThroughXmlSerialization()
    {
        var original = new PluginConfiguration
        {
            LiveChannelMode = LiveChannelSelectionMode.ExcludeSelected,
            SelectedLiveCategoryIds = new[] { 10, 20 },
        };
        var serializer = new XmlSerializer(typeof(PluginConfiguration));

        using var writer = new StringWriter();
        serializer.Serialize(writer, original);
        using var reader = new StringReader(writer.ToString());
        var roundtripped = (PluginConfiguration)serializer.Deserialize(reader)!;

        roundtripped.LiveChannelMode.Should().Be(LiveChannelSelectionMode.ExcludeSelected);
        roundtripped.SelectedLiveCategoryIds.Should().BeEquivalentTo(new[] { 10, 20 });
    }

    [Fact]
    public void LiveChannelSelectionMode_NumericValuesAreStable()
    {
        // GitHub #79 appended ExcludeSelected rather than slotting it next to Custom. Inserting a
        // member above Custom would renumber it, and a config not round-tripped by name would then
        // read every existing Custom setup as ExcludeSelected - inverting the user's channel list
        // rather than failing. Pin the numbering so that stays a deliberate choice.
        ((int)LiveChannelSelectionMode.IncludeAll).Should().Be(0);
        ((int)LiveChannelSelectionMode.Custom).Should().Be(1);
        ((int)LiveChannelSelectionMode.ExcludeSelected).Should().Be(2);
    }

    [Fact]
    public void ShouldMigrateToCustomMode_ExcludeSelectedMode_DoesNotMigrate()
    {
        // The upgrade migration only promotes IncludeAll configs that predate the mode flag.
        // A user who deliberately chose ExcludeSelected must never be flipped to Custom, which
        // would turn their exclusion list into an inclusion list.
        PluginConfiguration.ShouldMigrateToCustomMode(LiveChannelSelectionMode.ExcludeSelected, 5, 0).Should().BeFalse();
        PluginConfiguration.ShouldMigrateToCustomMode(LiveChannelSelectionMode.ExcludeSelected, 0, 3).Should().BeFalse();
    }

    [Fact]
    public void UseBetaChannel_DefaultsToFalse()
    {
        var config = new PluginConfiguration();
        config.UseBetaChannel.Should().BeFalse();
    }

    [Fact]
    public void UseBetaChannel_XmlRoundtrip_PreservesTrueValue()
    {
        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        var original = new PluginConfiguration { UseBetaChannel = true };

        using var writer = new StringWriter();
        serializer.Serialize(writer, original);
        using var reader = new StringReader(writer.ToString());
        var roundtripped = (PluginConfiguration)serializer.Deserialize(reader)!;

        roundtripped.UseBetaChannel.Should().BeTrue();
    }
}
