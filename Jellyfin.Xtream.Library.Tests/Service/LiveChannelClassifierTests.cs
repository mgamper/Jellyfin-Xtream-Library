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
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using FluentAssertions;
using Jellyfin.Xtream.Library.Service;
using Jellyfin.Xtream.Library.Service.Models;
using LiveChannelClassificationEvidence = Jellyfin.Xtream.Library.Service.Models.LiveChannelClassification.LiveChannelClassificationEvidence;
using LiveChannelEvidenceDimension = Jellyfin.Xtream.Library.Service.Models.LiveChannelClassification.LiveChannelEvidenceDimension;
using LiveChannelEvidenceMatchType = Jellyfin.Xtream.Library.Service.Models.LiveChannelClassification.LiveChannelEvidenceMatchType;
using LiveChannelEvidenceSource = Jellyfin.Xtream.Library.Service.Models.LiveChannelClassification.LiveChannelEvidenceSource;
using LiveChannelLanguage = Jellyfin.Xtream.Library.Service.Models.LiveChannelClassification.LiveChannelLanguage;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public sealed class LiveChannelClassifierTests
{
    [Fact]
    public void Classify_NullEntry_ThrowsArgumentNullException()
    {
        Action act = () => LiveChannelClassifier.Classify(null!, Categories());

        act.Should().Throw<ArgumentNullException>().WithParameterName("entry");
    }

    [Fact]
    public void Classify_NullCategories_ThrowsArgumentNullException()
    {
        Action act = () => LiveChannelClassifier.Classify(Entry(), null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("categories");
    }

    [Theory]
    [InlineData("DE: Example", "DE")]
    [InlineData("DE | Example", "DE")]
    [InlineData("DE - Example", "DE")]
    [InlineData("DE - Das Erste", "DE")]
    [InlineData("[DE] Example", "DE")]
    [InlineData("(DE) Example", "DE")]
    [InlineData("[DE] Das Erste", "DE")]
    [InlineData("(EN) BBC One", "EN")]
    [InlineData("Sport DE", "DE")]
    [InlineData("DE Sport", "DE")]
    [InlineData("DE Das Erste", "DE")]
    [InlineData("EN BBC One", "EN")]
    [InlineData("FR France 2", "FR")]
    [InlineData("IT Rai Uno", "IT")]
    [InlineData("EN: Example", "EN")]
    [InlineData("FR: Example", "FR")]
    [InlineData("IT: Example", "IT")]
    [InlineData("FR—France 2", "FR")]
    [InlineData("IT – Rai Uno", "IT")]
    [InlineData("DE DAZN", "DE")]
    [InlineData("FR Eurosport", "FR")]
    [InlineData("IT Sky Sport", "IT")]
    public void Classify_RecognizesSupportedLanguageMarkers(string name, string expectedLanguage)
    {
        var result = LiveChannelClassifier.Classify(Entry(name), Categories());

        result.Language.Should().Be(Enum.Parse<LiveChannelLanguage>(expectedLanguage));
        result.HasLanguageConflict.Should().BeFalse();
    }

    [Theory]
    [InlineData("De Palma TV")]
    [InlineData("Item Channel")]
    [InlineData("Entertainment")]
    [InlineData("friend")]
    [InlineData("AT: Example")]
    [InlineData("CH: Example")]
    [InlineData("UK: Example")]
    [InlineData("US: Example")]
    [InlineData("De Das Erste")]
    [InlineData("de Das Erste")]
    [InlineData("Fr France 2")]
    [InlineData("it Rai Uno")]
    public void Classify_DoesNotTreatAmbiguousWordsOrCountryCodesAsLanguage(string name)
    {
        var result = LiveChannelClassifier.Classify(Entry(name), Categories());

        result.Language.Should().Be(LiveChannelLanguage.Unknown);
        result.HasLanguageConflict.Should().BeFalse();
    }

    [Fact]
    public void Classify_LanguageRecognitionIsIndependentOfCurrentCulture()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");

            var result = LiveChannelClassifier.Classify(Entry("IT: Italian"), Categories());

            result.Language.Should().Be(LiveChannelLanguage.IT);
            result.HasLanguageConflict.Should().BeFalse();
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Theory]
    [InlineData("German", "DE")]
    [InlineData("English", "EN")]
    [InlineData("French", "FR")]
    [InlineData("Italian", "IT")]
    [InlineData("Deutsch", "DE")]
    [InlineData("Français", "FR")]
    [InlineData("Franc\u0327ais", "FR")]
    [InlineData("Italiano", "IT")]
    public void Classify_RecognizesAliasesInDirectCategories(string name, string expectedLanguage)
    {
        var entry = Entry("Example");
        entry.CategoryId = 10;

        var result = LiveChannelClassifier.Classify(entry, Categories((10, name, null)));

        result.Language.Should().Be(Enum.Parse<LiveChannelLanguage>(expectedLanguage));
        result.Evidence.Should().Contain(item =>
            item.Dimension == LiveChannelEvidenceDimension.Language
            && item.Source == LiveChannelEvidenceSource.DirectCategory
            && item.MatchType == LiveChannelEvidenceMatchType.LanguageAlias
            && item.CanonicalMarker == expectedLanguage);
    }

    [Theory]
    [InlineData("Deutsch", "DE")]
    [InlineData("English", "EN")]
    [InlineData("Français", "FR")]
    [InlineData("Italiano", "IT")]
    public void Classify_RecognizesAliasesInAncestorCategories(string name, string expectedLanguage)
    {
        var entry = Entry("Example");
        entry.CategoryId = 10;

        var result = LiveChannelClassifier.Classify(
            entry,
            Categories((10, "General", 20), (20, name, null)));

        result.Language.Should().Be(Enum.Parse<LiveChannelLanguage>(expectedLanguage));
        result.Evidence.Should().Contain(item =>
            item.Dimension == LiveChannelEvidenceDimension.Language
            && item.Source == LiveChannelEvidenceSource.AncestorCategory
            && item.MatchType == LiveChannelEvidenceMatchType.LanguageAlias
            && item.CategoryId == 20
            && item.CanonicalMarker == expectedLanguage);
    }

    [Theory]
    [InlineData("German Example")]
    [InlineData("English Channel")]
    [InlineData("French Connection")]
    [InlineData("Italian Job")]
    [InlineData("The Italian Job")]
    public void Classify_DoesNotTreatChannelNameAliasesAsLanguage(string name)
    {
        var result = LiveChannelClassifier.Classify(Entry(name), Categories());

        result.Language.Should().Be(LiveChannelLanguage.Unknown);
        result.HasLanguageConflict.Should().BeFalse();
        result.Evidence.Should().NotContain(item => item.Dimension == LiveChannelEvidenceDimension.Language);
    }

    [Theory]
    [InlineData("FR—Sender", "FR", false)]
    [InlineData("FR – Sender", "FR", false)]
    [InlineData("DE/Sport", "DE", true)]
    [InlineData("DE_Sport", "DE", true)]
    [InlineData("DE.Sport", "DE", true)]
    [InlineData("📺 DE: Sender", "DE", false)]
    [InlineData("DE: Sender 📺", "DE", false)]
    public void Classify_HandlesUnicodeSeparatorsAndSupplementaryCharacters(
        string name,
        string expectedLanguage,
        bool expectedSport)
    {
        var result = LiveChannelClassifier.Classify(Entry(name), Categories());

        result.Language.Should().Be(Enum.Parse<LiveChannelLanguage>(expectedLanguage));
        result.IsSport.Should().Be(expectedSport);
    }

    [Fact]
    public void Classify_UnknownLanguageDoesNotProduceOther()
    {
        var result = LiveChannelClassifier.Classify(Entry("AU: Example"), Categories());

        result.Language.Should().Be(LiveChannelLanguage.Unknown);
        result.Evidence.Should().BeEmpty();
    }

    [Fact]
    public void Classify_UsesDirectAndSecondaryCategoriesAndDeduplicatesTheirIds()
    {
        var categories = Categories(
            (10, "DE", null),
            (20, "Sports", null));
        var entry = Entry("Example");
        entry.CategoryId = 10;
        entry.CategoryIds = [20, 10, 20];

        var result = LiveChannelClassifier.Classify(entry, categories);

        result.Language.Should().Be(LiveChannelLanguage.DE);
        result.IsSport.Should().BeTrue();
        result.Evidence.Should().ContainSingle(item =>
            item.Dimension == LiveChannelEvidenceDimension.Language
            && item.Source == LiveChannelEvidenceSource.DirectCategory
            && item.CategoryId == 10);
        result.Evidence.Should().ContainSingle(item =>
            item.Dimension == LiveChannelEvidenceDimension.Sport
            && item.Source == LiveChannelEvidenceSource.DirectCategory
            && item.CategoryId == 20);
    }

    [Fact]
    public void Classify_ResolvesLanguageFromParentAndGrandparent()
    {
        var categories = Categories(
            (10, "Premium", 20),
            (20, "German", 30),
            (30, "Sports", null));
        var entry = Entry("Example");
        entry.CategoryId = 10;

        var result = LiveChannelClassifier.Classify(entry, categories);

        result.Language.Should().Be(LiveChannelLanguage.DE);
        result.Evidence.Should().ContainSingle(item =>
            item.Source == LiveChannelEvidenceSource.AncestorCategory
            && item.CategoryId == 20
            && item.HierarchyDepth == 1
            && item.CanonicalMarker == "DE");
        result.Evidence.Should().ContainSingle(item =>
            item.Dimension == LiveChannelEvidenceDimension.Sport
            && item.Source == LiveChannelEvidenceSource.AncestorCategory
            && item.CategoryId == 30
            && item.HierarchyDepth == 2);
    }

    [Fact]
    public void Classify_ResolvesLanguageFromGrandparentCategory()
    {
        var entry = Entry("Example");
        entry.CategoryId = 10;

        var result = LiveChannelClassifier.Classify(
            entry,
            Categories((10, "Premium", 20), (20, "General", 30), (30, "Italiano", null)));

        result.Language.Should().Be(LiveChannelLanguage.IT);
        result.Evidence.Should().ContainSingle(item =>
            item.Source == LiveChannelEvidenceSource.AncestorCategory
            && item.CategoryId == 30
            && item.HierarchyDepth == 2);
    }

    [Fact]
    public void Classify_UsesCategoryIdZeroOnlyWhenThatCategoryExists()
    {
        var entry = Entry("Example");
        entry.CategoryId = 0;

        LiveChannelClassifier.Classify(entry, Categories())
            .Language.Should().Be(LiveChannelLanguage.Unknown);

        LiveChannelClassifier.Classify(entry, Categories((0, "DE", null)))
            .Language.Should().Be(LiveChannelLanguage.DE);
    }

    [Fact]
    public void Classify_IgnoresMissingDirectCategoriesAndMissingParents()
    {
        var entry = Entry("Example");
        entry.CategoryId = 999;
        entry.CategoryIds = [10];

        var result = LiveChannelClassifier.Classify(
            entry,
            Categories((10, "Premium", 999)));

        result.Language.Should().Be(LiveChannelLanguage.Unknown);
        result.Evidence.Should().BeEmpty();
    }

    [Fact]
    public void Classify_IgnoresNullCategoryObjectsInTheLookup()
    {
        var entry = Entry("Example");
        entry.CategoryId = 10;
        var categories = new Dictionary<int, LiveChannelCatalogCategory>
        {
            [10] = null!,
        };

        var result = LiveChannelClassifier.Classify(entry, categories);

        result.Language.Should().Be(LiveChannelLanguage.Unknown);
        result.Evidence.Should().BeEmpty();
    }

    [Fact]
    public void Classify_StopsSelfAndMultiNodeCycles()
    {
        var categories = Categories(
            (10, "Sports", 10),
            (20, "Adult", 21),
            (21, "UFC", 20),
            (30, "Three", 31),
            (31, "Three parent", 32),
            (32, "Three grandparent", 30));
        var entry = Entry("Example");
        entry.CategoryIds = [10, 20, 30];

        var result = LiveChannelClassifier.Classify(entry, categories);

        result.Language.Should().Be(LiveChannelLanguage.Unknown);
        result.IsSport.Should().BeTrue();
        result.HasAdultEvidence.Should().BeTrue();
        result.Evidence.Should().ContainSingle(item =>
            item.Dimension == LiveChannelEvidenceDimension.Sport
            && item.Source == LiveChannelEvidenceSource.DirectCategory
            && item.CategoryId == 10);
        result.Evidence.Should().ContainSingle(item =>
            item.Dimension == LiveChannelEvidenceDimension.Adult
            && item.Source == LiveChannelEvidenceSource.DirectCategory
            && item.CategoryId == 20);
        result.Evidence.Should().ContainSingle(item =>
            item.Dimension == LiveChannelEvidenceDimension.Sport
            && item.Source == LiveChannelEvidenceSource.AncestorCategory
            && item.CategoryId == 21
            && item.HierarchyDepth == 1);
    }

    [Fact]
    public void Classify_UsesNearestSharedAncestorOnlyOnce()
    {
        var categories = Categories(
            (1, "Primary", 3),
            (2, "Secondary", 1),
            (3, "Sports", null));
        var entry = Entry("Example");
        entry.CategoryIds = [2, 1, 2];

        var result = LiveChannelClassifier.Classify(entry, categories);

        result.IsSport.Should().BeTrue();
        result.Evidence.Should().ContainSingle(item =>
            item.Source == LiveChannelEvidenceSource.AncestorCategory
            && item.CategoryId == 3
            && item.HierarchyDepth == 1);
    }

    [Fact]
    public void Classify_DirectCategoryAlsoReachedAsAncestorKeepsBothSourcesWithoutConflict()
    {
        var entry = Entry("Example");
        entry.CategoryIds = [10, 20];
        var categories = Categories(
            (10, "DE", null),
            (20, "Premium", 10));

        var result = LiveChannelClassifier.Classify(entry, categories);

        result.Language.Should().Be(LiveChannelLanguage.DE);
        result.HasLanguageConflict.Should().BeFalse();
        result.Evidence.Should().ContainSingle(item =>
            item.Dimension == LiveChannelEvidenceDimension.Language
            && item.Source == LiveChannelEvidenceSource.DirectCategory
            && item.CategoryId == 10);
        result.Evidence.Should().ContainSingle(item =>
            item.Dimension == LiveChannelEvidenceDimension.Language
            && item.Source == LiveChannelEvidenceSource.AncestorCategory
            && item.CategoryId == 10
            && item.HierarchyDepth == 1);
    }

    [Fact]
    public void Classify_TraversesDeepFiniteCategoryChainWithoutRecursion()
    {
        const int depth = 2000;
        var categories = new Dictionary<int, LiveChannelCatalogCategory>();
        for (var categoryId = 1; categoryId <= depth; categoryId++)
        {
            categories[categoryId] = new LiveChannelCatalogCategory
            {
                CategoryId = categoryId,
                CategoryName = categoryId == depth ? "DE" : "Intermediate",
                ParentId = categoryId == depth ? null : categoryId + 1,
            };
        }

        var entry = Entry("Example");
        entry.CategoryId = 1;
        var result = LiveChannelClassifier.Classify(entry, categories);

        result.Language.Should().Be(LiveChannelLanguage.DE);
        result.Evidence.Should().ContainSingle(item =>
            item.CategoryId == depth
            && item.HierarchyDepth == depth - 1);
    }

    [Fact]
    public void Classify_ReportsNoSignalAsUnknownWithoutConflict()
    {
        var result = LiveChannelClassifier.Classify(Entry("Example"), Categories());

        result.Language.Should().Be(LiveChannelLanguage.Unknown);
        result.HasLanguageConflict.Should().BeFalse();
        result.Evidence.Should().BeEmpty();
    }

    [Fact]
    public void Classify_UsesRawChannelNameForLanguageEvidence()
    {
        var result = LiveChannelClassifier.Classify(Entry("DE: Example HD"), Categories());

        result.Language.Should().Be(LiveChannelLanguage.DE);
        result.Evidence.Should().Contain(new LiveChannelClassificationEvidence(
            LiveChannelEvidenceDimension.Language,
            LiveChannelEvidenceSource.ChannelName,
            LiveChannelEvidenceMatchType.LanguageCode,
            "DE"));
    }

    [Fact]
    public void Classify_ConflictingLanguageSignalsProduceUnknownAndConflictEvidence()
    {
        var entry = Entry("EN: Example");
        entry.CategoryId = 10;
        var result = LiveChannelClassifier.Classify(entry, Categories((10, "German", null)));

        result.Language.Should().Be(LiveChannelLanguage.Unknown);
        result.HasLanguageConflict.Should().BeTrue();
        result.Evidence.Should().Contain(item =>
            item.Dimension == LiveChannelEvidenceDimension.LanguageConflict
            && item.Source == LiveChannelEvidenceSource.DirectCategory
            && item.MatchType == LiveChannelEvidenceMatchType.LanguageConflict
            && item.CanonicalMarker == "DE");
        result.Evidence.Should().Contain(item =>
            item.Dimension == LiveChannelEvidenceDimension.LanguageConflict
            && item.Source == LiveChannelEvidenceSource.ChannelName
            && item.MatchType == LiveChannelEvidenceMatchType.LanguageConflict
            && item.CanonicalMarker == "EN");
        result.Evidence.Should().Contain(item =>
            item.Dimension == LiveChannelEvidenceDimension.Language
            && item.Source == LiveChannelEvidenceSource.DirectCategory
            && item.MatchType == LiveChannelEvidenceMatchType.LanguageAlias
            && item.CanonicalMarker == "DE");
        result.Evidence.Should().Contain(item =>
            item.Dimension == LiveChannelEvidenceDimension.Language
            && item.Source == LiveChannelEvidenceSource.ChannelName
            && item.MatchType == LiveChannelEvidenceMatchType.LanguageCode
            && item.CanonicalMarker == "EN");
        result.Evidence
            .Where(item => item.Dimension == LiveChannelEvidenceDimension.LanguageConflict)
            .Select(item => item.CanonicalMarker)
            .Should()
            .BeEquivalentTo("DE", "EN");
    }

    [Fact]
    public void Classify_ConflictEvidenceIncludesEveryLanguageAcrossThreeSources()
    {
        var entry = Entry("EN: Example");
        entry.CategoryId = 10;

        var result = LiveChannelClassifier.Classify(
            entry,
            Categories((10, "DE", 20), (20, "Français", null)));

        result.Language.Should().Be(LiveChannelLanguage.Unknown);
        result.HasLanguageConflict.Should().BeTrue();
        result.Evidence
            .Where(item => item.Dimension == LiveChannelEvidenceDimension.LanguageConflict)
            .Select(item => item.CanonicalMarker)
            .Should()
            .BeEquivalentTo("DE", "EN", "FR");
        result.Evidence.Should().Contain(item =>
            item.Dimension == LiveChannelEvidenceDimension.LanguageConflict
            && item.Source == LiveChannelEvidenceSource.AncestorCategory
            && item.CategoryId == 20
            && item.HierarchyDepth == 1
            && item.CanonicalMarker == "FR");
    }

    [Fact]
    public void Classify_RepeatedSameLanguageSignalsDoNotConflict()
    {
        var entry = Entry("DE: Example");
        entry.CategoryId = 10;

        var result = LiveChannelClassifier.Classify(entry, Categories((10, "German", null)));

        result.Language.Should().Be(LiveChannelLanguage.DE);
        result.HasLanguageConflict.Should().BeFalse();
        result.Evidence.Should().NotContain(item => item.Dimension == LiveChannelEvidenceDimension.LanguageConflict);
    }

    [Theory]
    [InlineData("sport", "SPORT")]
    [InlineData("sports", "SPORTS")]
    [InlineData("football", "FOOTBALL")]
    [InlineData("soccer", "SOCCER")]
    [InlineData("basketball", "BASKETBALL")]
    [InlineData("hockey", "HOCKEY")]
    [InlineData("ice hockey", "HOCKEY")]
    [InlineData("motorsport", "MOTORSPORT")]
    [InlineData("boxing", "BOXING")]
    [InlineData("UFC", "UFC")]
    [InlineData("F1", "F1")]
    [InlineData("Formula 1", "FORMULA 1")]
    public void Classify_RecognizesGenericSportTokens(string name, string expectedMarker)
    {
        var result = LiveChannelClassifier.Classify(Entry(name), Categories());

        result.IsSport.Should().BeTrue();
        result.Evidence.Should().ContainSingle(item =>
            item.Dimension == LiveChannelEvidenceDimension.Sport
            && item.Source == LiveChannelEvidenceSource.ChannelName
            && item.MatchType == LiveChannelEvidenceMatchType.GenericSportToken
            && item.CanonicalMarker == expectedMarker);
    }

    [Theory]
    [InlineData("transport")]
    [InlineData("support")]
    [InlineData("sportswear")]
    [InlineData("sporting goods")]
    [InlineData("sporting")]
    [InlineData("F12")]
    [InlineData("Formula 10")]
    [InlineData("xufcx")]
    [InlineData("Sky Cinema")]
    [InlineData("Sky Atlantic")]
    [InlineData("Sky News")]
    [InlineData("Sky Nature")]
    [InlineData("Sky")]
    [InlineData("DAZNable")]
    [InlineData("xESPNx")]
    [InlineData("Eurotransport")]
    public void Classify_RejectsIncidentalSportSubstrings(string name)
    {
        var result = LiveChannelClassifier.Classify(Entry(name), Categories());

        result.IsSport.Should().BeFalse();
        result.Evidence.Should().NotContain(item => item.Dimension == LiveChannelEvidenceDimension.Sport);
    }

    [Theory]
    [InlineData("Sky Sport", "SKY_SPORT")]
    [InlineData("Sky Sports", "SKY_SPORTS")]
    [InlineData("Sky Sport Bundesliga", "SKY_SPORT")]
    [InlineData("Sky Sport F1", "SKY_SPORT")]
    [InlineData("Sky Sports Football", "SKY_SPORTS")]
    [InlineData("Sky-Sport", "SKY_SPORT")]
    [InlineData("Sky / Sport", "SKY_SPORT")]
    [InlineData("Sky. Sport", "SKY_SPORT")]
    [InlineData("SkySport", "SKY_SPORT")]
    [InlineData("SKYSPORT", "SKY_SPORT")]
    [InlineData("SKYSPORTS", "SKY_SPORTS")]
    [InlineData("DAZN", "DAZN")]
    [InlineData("dazn.com", "DAZN")]
    [InlineData("DAZN 1", "DAZN")]
    [InlineData("DE: DAZN 1", "DAZN")]
    [InlineData("ESPN", "ESPN")]
    [InlineData("ESPN+", "ESPN")]
    [InlineData("ESPN HD", "ESPN")]
    [InlineData("ESPN 2", "ESPN")]
    [InlineData("Eurosport", "EUROSPORT")]
    [InlineData("Eurosport 1", "EUROSPORT")]
    [InlineData("FR: Eurosport 2", "EUROSPORT")]
    public void Classify_RecognizesExplicitSportsBrands(string name, string expectedMarker)
    {
        var result = LiveChannelClassifier.Classify(Entry(name), Categories());

        result.IsSport.Should().BeTrue();
        result.Evidence.Should().Contain(item =>
            item.Dimension == LiveChannelEvidenceDimension.Sport
            && item.MatchType == LiveChannelEvidenceMatchType.SportsBrand
            && item.CanonicalMarker == expectedMarker);
    }

    [Theory]
    [InlineData("DE: DAZN", "DE", "DAZN")]
    [InlineData("FR: Eurosport", "FR", "EUROSPORT")]
    [InlineData("EN: ESPN", "EN", "ESPN")]
    [InlineData("IT: Sky Sport", "IT", "SKY_SPORT")]
    public void Classify_CombinesLanguageAndSportsBrand(string name, string language, string brand)
    {
        var result = LiveChannelClassifier.Classify(Entry(name), Categories());

        result.Language.Should().Be(Enum.Parse<LiveChannelLanguage>(language));
        result.IsSport.Should().BeTrue();
        result.HasLanguageConflict.Should().BeFalse();
        result.Evidence.Should().Contain(item =>
            item.Dimension == LiveChannelEvidenceDimension.Sport
            && item.MatchType == LiveChannelEvidenceMatchType.SportsBrand
            && item.CanonicalMarker == brand);
    }

    [Fact]
    public void Classify_DistinguishesGenericSportAndSportsBrandEvidence()
    {
        var result = LiveChannelClassifier.Classify(Entry("Sky Sport"), Categories());

        result.Evidence.Should().Contain(item =>
            item.MatchType == LiveChannelEvidenceMatchType.GenericSportToken
            && item.CanonicalMarker == "SPORT");
        result.Evidence.Should().Contain(item =>
            item.MatchType == LiveChannelEvidenceMatchType.SportsBrand
            && item.CanonicalMarker == "SKY_SPORT");
    }

    [Fact]
    public void Classify_RecognizesSportInAncestorCategory()
    {
        var entry = Entry("Example");
        entry.CategoryId = 10;

        var result = LiveChannelClassifier.Classify(
            entry,
            Categories((10, "Premium", 20), (20, "Sports", null)));

        result.IsSport.Should().BeTrue();
        result.Evidence.Should().ContainSingle(item =>
            item.Dimension == LiveChannelEvidenceDimension.Sport
            && item.Source == LiveChannelEvidenceSource.AncestorCategory
            && item.MatchType == LiveChannelEvidenceMatchType.GenericSportToken
            && item.CategoryId == 20
            && item.HierarchyDepth == 1);
    }

    [Fact]
    public void Classify_CombinesLanguageBrandAndAdultSignalsIndependently()
    {
        var entry = Entry("IT: Sky Sport");
        entry.CategoryId = 10;
        entry.IsAdult = true;

        var result = LiveChannelClassifier.Classify(entry, Categories((10, "Adult", null)));

        result.Language.Should().Be(LiveChannelLanguage.IT);
        result.IsSport.Should().BeTrue();
        result.HasAdultEvidence.Should().BeTrue();
        result.Evidence.Should().Contain(item =>
            item.Dimension == LiveChannelEvidenceDimension.Adult
            && item.Source == LiveChannelEvidenceSource.ProviderAdultFlag
            && item.MatchType == LiveChannelEvidenceMatchType.ProviderFlag
            && item.CanonicalMarker == "ADULT");
        result.Evidence.Should().Contain(item =>
            item.Dimension == LiveChannelEvidenceDimension.Adult
            && item.Source == LiveChannelEvidenceSource.DirectCategory
            && item.CanonicalMarker == "ADULT");
    }

    [Theory]
    [InlineData("adult")]
    [InlineData("adults")]
    [InlineData("XXX")]
    [InlineData("Erotik")]
    [InlineData("Erotic")]
    [InlineData("Porn")]
    public void Classify_RecognizesAdultTokensInCategories(string categoryName)
    {
        var entry = Entry("Regular channel");
        entry.CategoryId = 10;

        var result = LiveChannelClassifier.Classify(entry, Categories((10, categoryName, null)));

        result.HasAdultEvidence.Should().BeTrue();
        result.Evidence.Should().Contain(item =>
            item.Dimension == LiveChannelEvidenceDimension.Adult
            && item.Source == LiveChannelEvidenceSource.DirectCategory);
    }

    [Theory]
    [InlineData("adulteducation")]
    [InlineData("pornography")]
    [InlineData("18")]
    [InlineData("18+")]
    [InlineData("hot")]
    [InlineData("night")]
    [InlineData("sexy")]
    public void Classify_RejectsAmbiguousAdultCategoryTerms(string categoryName)
    {
        var entry = Entry("Regular channel");
        entry.CategoryId = 10;

        var result = LiveChannelClassifier.Classify(entry, Categories((10, categoryName, null)));

        result.HasAdultEvidence.Should().BeFalse();
        result.Evidence.Should().NotContain(item => item.Dimension == LiveChannelEvidenceDimension.Adult);
    }

    [Fact]
    public void Classify_RecognizesAdultTokensInAncestorCategories()
    {
        var entry = Entry("Regular channel");
        entry.CategoryId = 10;

        var result = LiveChannelClassifier.Classify(
            entry,
            Categories((10, "Premium", 20), (20, "Erotik", null)));

        result.HasAdultEvidence.Should().BeTrue();
        result.Evidence.Should().ContainSingle(item =>
            item.Dimension == LiveChannelEvidenceDimension.Adult
            && item.Source == LiveChannelEvidenceSource.AncestorCategory
            && item.CategoryId == 20
            && item.HierarchyDepth == 1);
    }

    [Fact]
    public void Classify_RecognizesAdultTokensInGrandparentCategories()
    {
        var entry = Entry("Regular channel");
        entry.CategoryId = 10;

        var result = LiveChannelClassifier.Classify(
            entry,
            Categories((10, "Premium", 20), (20, "General", 30), (30, "XXX", null)));

        result.HasAdultEvidence.Should().BeTrue();
        result.Evidence.Should().ContainSingle(item =>
            item.Dimension == LiveChannelEvidenceDimension.Adult
            && item.Source == LiveChannelEvidenceSource.AncestorCategory
            && item.CategoryId == 30
            && item.HierarchyDepth == 2);
    }

    [Fact]
    public void Classify_AdultEvidenceIsIndependentOfLanguageConflict()
    {
        var entry = Entry("EN: Adult channel");
        entry.CategoryId = 10;
        entry.IsAdult = true;

        var result = LiveChannelClassifier.Classify(
            entry,
            Categories((10, "German Adult", null)));

        result.Language.Should().Be(LiveChannelLanguage.Unknown);
        result.HasLanguageConflict.Should().BeTrue();
        result.HasAdultEvidence.Should().BeTrue();
        result.Evidence.Should().Contain(item =>
            item.Dimension == LiveChannelEvidenceDimension.LanguageConflict
            && item.CanonicalMarker == "DE");
        result.Evidence.Should().Contain(item =>
            item.Dimension == LiveChannelEvidenceDimension.LanguageConflict
            && item.CanonicalMarker == "EN");
    }

    [Fact]
    public void Classify_DoesNotUseChannelNameForAdultEvidence()
    {
        var result = LiveChannelClassifier.Classify(Entry("Adult XXX Erotik Porn"), Categories());

        result.HasAdultEvidence.Should().BeFalse();
        result.Evidence.Should().NotContain(item => item.Dimension == LiveChannelEvidenceDimension.Adult);
    }

    [Fact]
    public void Classify_SortsAndDeduplicatesEvidenceAndIsValueEqual()
    {
        var firstEntry = Entry("DE: DAZN");
        firstEntry.CategoryId = 10;
        var firstCategories = Categories((10, "Sports", null), (20, "German", null));
        firstEntry.CategoryIds = [10, 20, 10];

        var secondEntry = Entry("DE: DAZN");
        secondEntry.CategoryId = 10;
        secondEntry.CategoryIds = [20, 10];
        var secondCategories = Categories((20, "German", null), (10, "Sports", null));

        var first = LiveChannelClassifier.Classify(firstEntry, firstCategories);
        var second = LiveChannelClassifier.Classify(secondEntry, secondCategories);
        var third = LiveChannelClassifier.Classify(secondEntry, secondCategories);
        var different = LiveChannelClassifier.Classify(Entry("EN: DAZN"), secondCategories);

        first.Should().Be(second);
        second.Should().Be(first);
        first.Should().Be(third);
        first.Should().NotBe(different);
        first.Evidence.Should().Equal(second.Evidence);
        first.GetHashCode().Should().Be(second.GetHashCode());
        first.Evidence.Should().OnlyHaveUniqueItems();
        first.Evidence.Should().BeInAscendingOrder(item => item.Dimension);
    }

    [Fact]
    public void Classify_DoesNotMutateEntryCategoriesOrCategoryObjects()
    {
        var entry = Entry("DE: DAZN");
        entry.CategoryId = 10;
        entry.CategoryIds = [20, 10, 20];
        var categories = Categories((10, "Sports", 30), (20, "Premium", 30), (30, "German", null));
        var originalCategoryIds = entry.CategoryIds;
        var originalIds = entry.CategoryIds.ToArray();
        var originalCategoryIdsByKey = categories.ToDictionary(pair => pair.Key, pair => pair.Value.CategoryId);
        var originalNames = categories.ToDictionary(pair => pair.Key, pair => pair.Value.CategoryName);
        var originalParents = categories.ToDictionary(pair => pair.Key, pair => pair.Value.ParentId);
        var originalObjects = categories.ToDictionary(pair => pair.Key, pair => pair.Value);

        _ = LiveChannelClassifier.Classify(entry, categories);

        entry.Name.Should().Be("DE: DAZN");
        entry.CategoryId.Should().Be(10);
        entry.CategoryIds.Should().BeSameAs(originalCategoryIds);
        entry.CategoryIds.Should().Equal(originalIds);
        categories.Keys.Should().BeEquivalentTo(originalNames.Keys);
        foreach (var category in categories)
        {
            category.Value.Should().BeSameAs(originalObjects[category.Key]);
            category.Value.CategoryId.Should().Be(originalCategoryIdsByKey[category.Key]);
            category.Value.CategoryName.Should().Be(originalNames[category.Key]);
            category.Value.ParentId.Should().Be(originalParents[category.Key]);
        }
    }

    [Fact]
    public void Classify_EvidenceCollectionCannotBeMutatedByCaller()
    {
        var result = LiveChannelClassifier.Classify(Entry("DE: DAZN"), Categories());
        var evidence = result.Evidence.Should().BeAssignableTo<IList<LiveChannelClassificationEvidence>>().Subject;
        Action act = () => evidence.Add(new LiveChannelClassificationEvidence(
            LiveChannelEvidenceDimension.Adult,
            LiveChannelEvidenceSource.ChannelName,
            LiveChannelEvidenceMatchType.AdultToken,
            "ADULT"));

        act.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void Classify_HandlesNullAndEmptyModelStrings()
    {
        var entry = Entry(null!);
        entry.CategoryId = 10;
        var result = LiveChannelClassifier.Classify(
            entry,
            Categories((10, null!, null)));

        result.Language.Should().Be(LiveChannelLanguage.Unknown);
        result.IsSport.Should().BeFalse();
        result.HasAdultEvidence.Should().BeFalse();
        result.Evidence.Should().BeEmpty();
    }

    [Fact]
    public void Classify_HandlesEmptyCategoriesAndEntryWithoutCategoryIds()
    {
        var entry = Entry("Example");

        var result = LiveChannelClassifier.Classify(entry, Categories());

        result.Language.Should().Be(LiveChannelLanguage.Unknown);
        result.Evidence.Should().BeEmpty();
    }

    private static LiveChannelCatalogEntry Entry(string? name = "Example")
        => new() { Name = name! };

    private static Dictionary<int, LiveChannelCatalogCategory> Categories(
        params (int CategoryId, string? CategoryName, int? ParentId)[] categories)
        => categories.ToDictionary(
            item => item.CategoryId,
            item => new LiveChannelCatalogCategory
            {
                CategoryId = item.CategoryId,
                CategoryName = item.CategoryName!,
                ParentId = item.ParentId,
            });
}
