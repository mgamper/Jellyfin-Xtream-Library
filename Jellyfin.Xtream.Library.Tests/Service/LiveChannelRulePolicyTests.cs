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

using System;
using FluentAssertions;
using Jellyfin.Xtream.Library.Service;
using Jellyfin.Xtream.Library.Service.Models;
using LiveChannelLanguage = Jellyfin.Xtream.Library.Service.Models.LiveChannelClassification.LiveChannelLanguage;
using LiveChannelUnknownBehavior = Jellyfin.Xtream.Library.Service.Models.LiveChannelRulePolicyConfig.UnknownLanguageBehavior;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public sealed class LiveChannelRulePolicyTests
{
    [Fact]
    public void Evaluate_NullClassification_Throws()
    {
        Action act = () => LiveChannelRulePolicy.Evaluate(
            null!,
            CreateConfig());

        act.Should().Throw<ArgumentNullException>().WithParameterName("classification");
    }

    [Fact]
    public void Evaluate_NullConfig_Throws()
    {
        Action act = () => LiveChannelRulePolicy.Evaluate(
            Classification(LiveChannelLanguage.DE),
            null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("config");
    }

    [Fact]
    public void Config_NullPreferredLanguages_Throws()
    {
        Action act = () => new LiveChannelRulePolicyConfig(
            true,
            false,
            null!,
            [LiveChannelLanguage.DE],
            LiveChannelUnknownBehavior.Keep);

        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("preferredLanguages");
    }

    [Fact]
    public void Config_NullSportLanguages_Throws()
    {
        Action act = () => new LiveChannelRulePolicyConfig(
            true,
            false,
            [LiveChannelLanguage.DE],
            null!,
            LiveChannelUnknownBehavior.Keep);

        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("sportExceptionLanguages");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(999)]
    public void Config_InvalidUnknownBehavior_Throws(int value)
    {
        Action act = () => new LiveChannelRulePolicyConfig(
            true,
            false,
            [LiveChannelLanguage.DE],
            [LiveChannelLanguage.DE],
            (LiveChannelUnknownBehavior)value);

        act.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("unknownBehavior");
    }

    [Theory]
    [InlineData("DE")]
    [InlineData("EN")]
    [InlineData("Other")]
    [InlineData("Unknown")]
    public void FeatureDisabled_KeepsEveryClassification(string languageName)
    {
        var language = Enum.Parse<LiveChannelLanguage>(languageName);
        var classification = Classification(
            language,
            isSport: true,
            hasAdultEvidence: true,
            hasLanguageConflict: language == LiveChannelLanguage.Unknown);
        var config = CreateConfig(enabled: false, unknownBehavior: LiveChannelUnknownBehavior.Exclude);

        var result = LiveChannelRulePolicy.Evaluate(classification, config);

        result.Decision.Should().Be(LiveChannelRuleDecision.Keep);
        result.Reason.Should().Be(LiveChannelRuleReason.FeatureDisabled);
        result.HasLanguageConflict.Should().Be(classification.HasLanguageConflict);
    }

    [Fact]
    public void FeatureDisabled_KeepsUndefinedClassificationLanguage()
    {
        var classification = Classification((LiveChannelLanguage)999, hasAdultEvidence: true);

        var result = LiveChannelRulePolicy.Evaluate(
            classification,
            CreateConfig(
                enabled: false,
                unknownBehavior: LiveChannelUnknownBehavior.Exclude));

        result.Decision.Should().Be(LiveChannelRuleDecision.Keep);
        result.Reason.Should().Be(LiveChannelRuleReason.FeatureDisabled);
        result.Language.Should().Be((LiveChannelLanguage)999);
        result.HasAdultEvidence.Should().BeTrue();
    }

    [Fact]
    public void DE_Normal_KeepsPreferred()
    {
        var result = Evaluate(LiveChannelLanguage.DE);

        result.Decision.Should().Be(LiveChannelRuleDecision.Keep);
        result.Reason.Should().Be(LiveChannelRuleReason.PreferredLanguage);
    }

    [Theory]
    [InlineData("EN")]
    [InlineData("FR")]
    [InlineData("IT")]
    public void NormalNonpreferredLanguages_AreExcluded(string languageName)
    {
        var language = Enum.Parse<LiveChannelLanguage>(languageName);
        var result = Evaluate(language);

        result.Decision.Should().Be(LiveChannelRuleDecision.Exclude);
        result.Reason.Should().Be(LiveChannelRuleReason.LanguageNotAllowed);
    }

    [Fact]
    public void PreferredENNormal_KeepsPreferred()
    {
        var result = LiveChannelRulePolicy.Evaluate(
            Classification(LiveChannelLanguage.EN),
            CreateConfig(preferredLanguages: [LiveChannelLanguage.EN]));

        result.Decision.Should().Be(LiveChannelRuleDecision.Keep);
        result.Reason.Should().Be(LiveChannelRuleReason.PreferredLanguage);
    }

    [Fact]
    public void MultiplePreferredLanguages_AreSupported()
    {
        var config = CreateConfig(preferredLanguages:
            [LiveChannelLanguage.EN, LiveChannelLanguage.FR]);

        LiveChannelRulePolicy.Evaluate(
            Classification(LiveChannelLanguage.EN),
            config).Reason.Should().Be(LiveChannelRuleReason.PreferredLanguage);
        LiveChannelRulePolicy.Evaluate(
            Classification(LiveChannelLanguage.FR),
            config).Reason.Should().Be(LiveChannelRuleReason.PreferredLanguage);
    }

    [Fact]
    public void EmptyPreferredLanguages_AllowNone()
    {
        var config = CreateConfig(preferredLanguages: []);

        LiveChannelRulePolicy.Evaluate(
            Classification(LiveChannelLanguage.DE),
            config).Reason.Should().Be(LiveChannelRuleReason.LanguageNotAllowed);
    }

    [Theory]
    [InlineData("DE")]
    [InlineData("EN")]
    [InlineData("FR")]
    [InlineData("IT")]
    public void SportLanguageException_KeepsAllowedLanguage(string languageName)
    {
        var language = Enum.Parse<LiveChannelLanguage>(languageName);
        var config = CreateConfig(
            preferredLanguages: [LiveChannelLanguage.DE],
            sportExceptionLanguages:
            [LiveChannelLanguage.DE, LiveChannelLanguage.EN, LiveChannelLanguage.FR, LiveChannelLanguage.IT]);
        var result = LiveChannelRulePolicy.Evaluate(
            Classification(language, isSport: true),
            config);

        if (language == LiveChannelLanguage.DE)
        {
            result.Reason.Should().Be(LiveChannelRuleReason.PreferredLanguage);
        }
        else
        {
            result.Reason.Should().Be(LiveChannelRuleReason.SportLanguageException);
        }

        result.Decision.Should().Be(LiveChannelRuleDecision.Keep);
    }

    [Fact]
    public void SportLanguageAbsentFromExceptionSet_IsExcluded()
    {
        var result = LiveChannelRulePolicy.Evaluate(
            Classification(LiveChannelLanguage.EN, isSport: true),
            CreateConfig(
                preferredLanguages: [],
                sportExceptionLanguages: [LiveChannelLanguage.DE]));

        result.Decision.Should().Be(LiveChannelRuleDecision.Exclude);
        result.Reason.Should().Be(LiveChannelRuleReason.LanguageNotAllowed);
    }

    [Theory]
    [InlineData("Other")]
    [InlineData("Unknown")]
    public void OtherAndUnknownSport_FollowAppropriatePolicy(string languageName)
    {
        var language = Enum.Parse<LiveChannelLanguage>(languageName);
        if (language == LiveChannelLanguage.Unknown)
        {
            var keepResult = LiveChannelRulePolicy.Evaluate(
                Classification(language, isSport: true),
                CreateConfig(unknownBehavior: LiveChannelUnknownBehavior.Keep));
            keepResult.Decision.Should().Be(LiveChannelRuleDecision.Keep);
            keepResult.Reason.Should().Be(LiveChannelRuleReason.UnknownAllowed);
        }
        else
        {
            var result = LiveChannelRulePolicy.Evaluate(
                Classification(language, isSport: true),
                CreateConfig());
            result.Decision.Should().Be(LiveChannelRuleDecision.Exclude);
            result.Reason.Should().Be(LiveChannelRuleReason.LanguageNotAllowed);
        }
    }

    [Fact]
    public void UnknownNormalKeep_IsAllowed()
    {
        var result = LiveChannelRulePolicy.Evaluate(
            Classification(LiveChannelLanguage.Unknown),
            CreateConfig(unknownBehavior: LiveChannelUnknownBehavior.Keep));

        result.Decision.Should().Be(LiveChannelRuleDecision.Keep);
        result.Reason.Should().Be(LiveChannelRuleReason.UnknownAllowed);
    }

    [Fact]
    public void UnknownNormalExclude_IsExcluded()
    {
        var result = LiveChannelRulePolicy.Evaluate(
            Classification(LiveChannelLanguage.Unknown),
            CreateConfig(unknownBehavior: LiveChannelUnknownBehavior.Exclude));

        result.Decision.Should().Be(LiveChannelRuleDecision.Exclude);
        result.Reason.Should().Be(LiveChannelRuleReason.UnknownExcluded);
    }

    [Fact]
    public void UnknownSportKeep_IsAllowed()
    {
        var result = LiveChannelRulePolicy.Evaluate(
            Classification(LiveChannelLanguage.Unknown, isSport: true),
            CreateConfig(unknownBehavior: LiveChannelUnknownBehavior.Keep));

        result.Decision.Should().Be(LiveChannelRuleDecision.Keep);
        result.Reason.Should().Be(LiveChannelRuleReason.UnknownAllowed);
    }

    [Fact]
    public void UnknownSportExclude_IsExcluded()
    {
        var result = LiveChannelRulePolicy.Evaluate(
            Classification(LiveChannelLanguage.Unknown, isSport: true),
            CreateConfig(unknownBehavior: LiveChannelUnknownBehavior.Exclude));

        result.Decision.Should().Be(LiveChannelRuleDecision.Exclude);
        result.Reason.Should().Be(LiveChannelRuleReason.UnknownExcluded);
    }

    [Fact]
    public void ConflictKeep_RetainsDiagnostic()
    {
        var result = LiveChannelRulePolicy.Evaluate(
            Classification(LiveChannelLanguage.Unknown, hasLanguageConflict: true),
            CreateConfig(unknownBehavior: LiveChannelUnknownBehavior.Keep));

        result.Decision.Should().Be(LiveChannelRuleDecision.Keep);
        result.Reason.Should().Be(LiveChannelRuleReason.UnknownAllowed);
        result.HasLanguageConflict.Should().BeTrue();
    }

    [Fact]
    public void ConflictExclude_RetainsDiagnostic()
    {
        var result = LiveChannelRulePolicy.Evaluate(
            Classification(LiveChannelLanguage.Unknown, isSport: true, hasLanguageConflict: true),
            CreateConfig(unknownBehavior: LiveChannelUnknownBehavior.Exclude));

        result.Decision.Should().Be(LiveChannelRuleDecision.Exclude);
        result.Reason.Should().Be(LiveChannelRuleReason.UnknownExcluded);
        result.HasLanguageConflict.Should().BeTrue();
    }

    [Theory]
    [InlineData("DE", false)]
    [InlineData("EN", true)]
    [InlineData("Unknown", false)]
    public void AdultEvidence_BlocksBeforeLanguageAndSport(
        string languageName,
        bool isSport)
    {
        var language = Enum.Parse<LiveChannelLanguage>(languageName);
        var result = LiveChannelRulePolicy.Evaluate(
            Classification(language, isSport: isSport, hasAdultEvidence: true),
            CreateConfig(includeAdultChannels: false));

        result.Decision.Should().Be(LiveChannelRuleDecision.Exclude);
        result.Reason.Should().Be(LiveChannelRuleReason.AdultBlocked);
    }

    [Fact]
    public void AdultAllowed_DE_FollowsPreferredPolicy()
    {
        var result = LiveChannelRulePolicy.Evaluate(
            Classification(LiveChannelLanguage.DE, hasAdultEvidence: true),
            CreateConfig(includeAdultChannels: true));

        result.Decision.Should().Be(LiveChannelRuleDecision.Keep);
        result.Reason.Should().Be(LiveChannelRuleReason.PreferredLanguage);
    }

    [Fact]
    public void AdultAllowed_ENSport_FollowsSportPolicy()
    {
        var result = LiveChannelRulePolicy.Evaluate(
            Classification(LiveChannelLanguage.EN, isSport: true, hasAdultEvidence: true),
            CreateConfig(includeAdultChannels: true));

        result.Decision.Should().Be(LiveChannelRuleDecision.Keep);
        result.Reason.Should().Be(LiveChannelRuleReason.SportLanguageException);
    }

    [Fact]
    public void AdultAllowed_ENNormal_IsExcludedByLanguage()
    {
        var result = LiveChannelRulePolicy.Evaluate(
            Classification(LiveChannelLanguage.EN, hasAdultEvidence: true),
            CreateConfig(includeAdultChannels: true));

        result.Decision.Should().Be(LiveChannelRuleDecision.Exclude);
        result.Reason.Should().Be(LiveChannelRuleReason.LanguageNotAllowed);
    }

    [Theory]
    [InlineData("Other")]
    [InlineData("-1")]
    public void OtherOrInvalidLanguage_IsExcluded(string languageName)
    {
        var language = languageName == "-1"
            ? (LiveChannelLanguage)(-1)
            : Enum.Parse<LiveChannelLanguage>(languageName);
        var result = LiveChannelRulePolicy.Evaluate(
            Classification(language, isSport: true),
            CreateConfig(
                preferredLanguages: [language],
                sportExceptionLanguages: [language]));

        result.Decision.Should().Be(LiveChannelRuleDecision.Exclude);
        result.Reason.Should().Be(LiveChannelRuleReason.LanguageNotAllowed);
    }

    [Fact]
    public void Canonicalization_ReorderedAndDuplicatedSetsAreEqual()
    {
        var first = CreateConfig(
            preferredLanguages: [LiveChannelLanguage.DE, LiveChannelLanguage.EN],
            sportExceptionLanguages: [LiveChannelLanguage.IT, LiveChannelLanguage.FR]);
        var second = CreateConfig(
            preferredLanguages: [LiveChannelLanguage.EN, LiveChannelLanguage.DE, LiveChannelLanguage.DE],
            sportExceptionLanguages: [LiveChannelLanguage.FR, LiveChannelLanguage.IT, LiveChannelLanguage.FR]);

        first.Should().Be(second);
        first.GetHashCode().Should().Be(second.GetHashCode());
    }

    [Fact]
    public void Canonicalization_CallerMutationDoesNotAlterConfig()
    {
        var preferred = new[] { LiveChannelLanguage.DE, LiveChannelLanguage.EN };
        var sport = new[] { LiveChannelLanguage.EN, LiveChannelLanguage.FR };
        var config = new LiveChannelRulePolicyConfig(
            true,
            false,
            preferred,
            sport,
            LiveChannelUnknownBehavior.Keep);

        preferred[0] = LiveChannelLanguage.IT;
        sport[0] = LiveChannelLanguage.IT;

        config.PreferredLanguages.Should().Equal(
            LiveChannelLanguage.DE,
            LiveChannelLanguage.EN);
        config.SportExceptionLanguages.Should().Equal(
            LiveChannelLanguage.EN,
            LiveChannelLanguage.FR);
    }

    [Fact]
    public void Canonicalization_ExposedCollectionsCannotBeMutated()
    {
        var config = CreateConfig(preferredLanguages: [LiveChannelLanguage.DE]);
        var exposedLanguages = (IList<LiveChannelLanguage>)config.PreferredLanguages;

        Action act = () => exposedLanguages[0] = LiveChannelLanguage.IT;

        act.Should().Throw<NotSupportedException>();
        config.PreferredLanguages.Should().Equal(LiveChannelLanguage.DE);
    }

    [Fact]
    public void Canonicalization_EnumeratesEachInputOnceAndOrdersSupportedLanguages()
    {
        var preferredEnumerationCount = 0;
        var sportEnumerationCount = 0;

        IEnumerable<LiveChannelLanguage> PreferredLanguages()
        {
            preferredEnumerationCount++;
            if (preferredEnumerationCount > 1)
            {
                throw new InvalidOperationException("Preferred languages were enumerated more than once.");
            }

            yield return LiveChannelLanguage.IT;
            yield return LiveChannelLanguage.Unknown;
            yield return LiveChannelLanguage.DE;
            yield return LiveChannelLanguage.EN;
            yield return LiveChannelLanguage.Other;
            yield return LiveChannelLanguage.FR;
            yield return LiveChannelLanguage.EN;
            yield return (LiveChannelLanguage)999;
        }

        IEnumerable<LiveChannelLanguage> SportExceptionLanguages()
        {
            sportEnumerationCount++;
            if (sportEnumerationCount > 1)
            {
                throw new InvalidOperationException("Sport languages were enumerated more than once.");
            }

            yield return LiveChannelLanguage.FR;
            yield return LiveChannelLanguage.DE;
            yield return LiveChannelLanguage.DE;
        }

        var config = new LiveChannelRulePolicyConfig(
            true,
            false,
            PreferredLanguages(),
            SportExceptionLanguages(),
            LiveChannelUnknownBehavior.Keep);

        preferredEnumerationCount.Should().Be(1);
        sportEnumerationCount.Should().Be(1);
        config.PreferredLanguages.Should().Equal(
            LiveChannelLanguage.DE,
            LiveChannelLanguage.EN,
            LiveChannelLanguage.FR,
            LiveChannelLanguage.IT);
        config.SportExceptionLanguages.Should().Equal(
            LiveChannelLanguage.DE,
            LiveChannelLanguage.FR);
    }

    [Fact]
    public void Canonicalization_InvalidLanguagesAreRemoved()
    {
        var config = new LiveChannelRulePolicyConfig(
            true,
            false,
            [
                LiveChannelLanguage.Unknown,
                LiveChannelLanguage.Other,
                LiveChannelLanguage.EN,
                (LiveChannelLanguage)(-1),
                (LiveChannelLanguage)999,
            ],
            [
                (LiveChannelLanguage)(-1),
                (LiveChannelLanguage)999,
                LiveChannelLanguage.FR,
            ],
            LiveChannelUnknownBehavior.Keep);

        config.PreferredLanguages.Should().Equal(LiveChannelLanguage.EN);
        config.SportExceptionLanguages.Should().Equal(LiveChannelLanguage.FR);
    }

    [Fact]
    public void CreateDefault_HasExpectedEffectivePolicy()
    {
        var config = LiveChannelRulePolicyConfig.CreateDefault();

        config.Enabled.Should().BeFalse();
        config.IncludeAdultChannels.Should().BeFalse();
        config.PreferredLanguages.Should().Equal(LiveChannelLanguage.DE);
        config.SportExceptionLanguages.Should().Equal(
            LiveChannelLanguage.DE,
            LiveChannelLanguage.EN,
            LiveChannelLanguage.FR,
            LiveChannelLanguage.IT);
        config.UnknownBehavior.Should().Be(LiveChannelUnknownBehavior.Keep);
    }

    [Fact]
    public void EmptySportExceptions_AllowNone()
    {
        var config = CreateConfig(
            preferredLanguages: [],
            sportExceptionLanguages: []);

        LiveChannelRulePolicy.Evaluate(
            Classification(LiveChannelLanguage.EN, isSport: true),
            config).Reason.Should().Be(LiveChannelRuleReason.LanguageNotAllowed);
    }

    [Fact]
    public void RepeatedEvaluationIsEqualAndInputClassificationIsUnchanged()
    {
        var classification = Classification(
            LiveChannelLanguage.EN,
            isSport: true,
            hasAdultEvidence: true,
            hasLanguageConflict: false);
        var languageBefore = classification.Language;
        var sportBefore = classification.IsSport;
        var adultBefore = classification.HasAdultEvidence;
        var conflictBefore = classification.HasLanguageConflict;
        var config = CreateConfig(includeAdultChannels: true);

        var first = LiveChannelRulePolicy.Evaluate(classification, config);
        var second = LiveChannelRulePolicy.Evaluate(classification, config);

        first.Should().Be(second);
        classification.Language.Should().Be(languageBefore);
        classification.IsSport.Should().Be(sportBefore);
        classification.HasAdultEvidence.Should().Be(adultBefore);
        classification.HasLanguageConflict.Should().Be(conflictBefore);
    }

    [Fact]
    public void EquivalentConfigsProduceEqualResults()
    {
        var firstConfig = CreateConfig(preferredLanguages:
            [LiveChannelLanguage.DE, LiveChannelLanguage.EN]);
        var secondConfig = CreateConfig(preferredLanguages:
            [LiveChannelLanguage.EN, LiveChannelLanguage.DE, LiveChannelLanguage.DE]);
        var classification = Classification(LiveChannelLanguage.EN);

        LiveChannelRulePolicy.Evaluate(classification, firstConfig)
            .Should().Be(LiveChannelRulePolicy.Evaluate(classification, secondConfig));
    }

    [Fact]
    public void Results_AreNotEqualWhenReasonOrDiagnosticsDiffer()
    {
        var unknown = Classification(LiveChannelLanguage.Unknown);
        var allowed = LiveChannelRulePolicy.Evaluate(
            unknown,
            CreateConfig(unknownBehavior: LiveChannelUnknownBehavior.Keep));
        var excluded = LiveChannelRulePolicy.Evaluate(
            unknown,
            CreateConfig(unknownBehavior: LiveChannelUnknownBehavior.Exclude));
        var conflict = LiveChannelRulePolicy.Evaluate(
            Classification(LiveChannelLanguage.Unknown, hasLanguageConflict: true),
            CreateConfig(unknownBehavior: LiveChannelUnknownBehavior.Keep));

        allowed.Reason.Should().Be(LiveChannelRuleReason.UnknownAllowed);
        excluded.Reason.Should().Be(LiveChannelRuleReason.UnknownExcluded);
        allowed.Should().NotBe(excluded);
        conflict.Reason.Should().Be(allowed.Reason);
        conflict.Should().NotBe(allowed);
    }

    [Fact]
    public void Result_CopiesAllClassificationDiagnostics()
    {
        var classification = Classification(
            LiveChannelLanguage.EN,
            isSport: true,
            hasAdultEvidence: true,
            hasLanguageConflict: true);

        var result = LiveChannelRulePolicy.Evaluate(
            classification,
            CreateConfig(
                includeAdultChannels: true,
                preferredLanguages: [],
                sportExceptionLanguages: [LiveChannelLanguage.EN]));

        result.Decision.Should().Be(LiveChannelRuleDecision.Keep);
        result.Reason.Should().Be(LiveChannelRuleReason.SportLanguageException);
        result.HasLanguageConflict.Should().BeTrue();
        result.Language.Should().Be(LiveChannelLanguage.EN);
        result.IsSport.Should().BeTrue();
        result.HasAdultEvidence.Should().BeTrue();
    }

    private static LiveChannelRulePolicyConfig CreateConfig(
        bool enabled = true,
        bool includeAdultChannels = false,
        LiveChannelUnknownBehavior unknownBehavior = LiveChannelUnknownBehavior.Keep,
        LiveChannelLanguage[]? preferredLanguages = null,
        LiveChannelLanguage[]? sportExceptionLanguages = null)
        => new(
            enabled,
            includeAdultChannels,
            preferredLanguages ?? [LiveChannelLanguage.DE],
            sportExceptionLanguages ??
            [
                LiveChannelLanguage.DE,
                LiveChannelLanguage.EN,
                LiveChannelLanguage.FR,
                LiveChannelLanguage.IT,
            ],
            unknownBehavior);

    private static LiveChannelRuleResult Evaluate(LiveChannelLanguage language)
        => LiveChannelRulePolicy.Evaluate(
            Classification(language),
            CreateConfig());

    private static LiveChannelClassification Classification(
        LiveChannelLanguage language,
        bool isSport = false,
        bool hasAdultEvidence = false,
        bool hasLanguageConflict = false)
        => new(
            language,
            isSport,
            hasAdultEvidence,
            hasLanguageConflict,
            Array.Empty<LiveChannelClassification.LiveChannelClassificationEvidence>());
}
