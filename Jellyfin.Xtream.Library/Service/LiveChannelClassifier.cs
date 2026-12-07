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
using System.Text;
using Jellyfin.Xtream.Library.Service.Models;
using LiveChannelClassificationEvidence = Jellyfin.Xtream.Library.Service.Models.LiveChannelClassification.LiveChannelClassificationEvidence;
using LiveChannelEvidenceDimension = Jellyfin.Xtream.Library.Service.Models.LiveChannelClassification.LiveChannelEvidenceDimension;
using LiveChannelEvidenceMatchType = Jellyfin.Xtream.Library.Service.Models.LiveChannelClassification.LiveChannelEvidenceMatchType;
using LiveChannelEvidenceSource = Jellyfin.Xtream.Library.Service.Models.LiveChannelClassification.LiveChannelEvidenceSource;
using LiveChannelLanguage = Jellyfin.Xtream.Library.Service.Models.LiveChannelClassification.LiveChannelLanguage;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Classifies explicit language, sport, and adult signals in raw Live TV listing data.
/// </summary>
internal static class LiveChannelClassifier
{
    /// <summary>
    /// Classifies one raw channel using only its provider-local categories and raw name.
    /// </summary>
    /// <param name="entry">The raw provider listing entry.</param>
    /// <param name="categories">The provider-local category lookup.</param>
    /// <returns>The classification and its structured evidence.</returns>
    internal static LiveChannelClassification Classify(
        LiveChannelCatalogEntry entry,
        IReadOnlyDictionary<int, LiveChannelCatalogCategory> categories)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(categories);

        var evidence = new List<LiveChannelClassificationEvidence>();
        var languageEvidence = new List<LiveChannelClassificationEvidence>();
        var directCategories = GetDirectCategoryIds(entry)
            .Where(categoryId => categories.TryGetValue(categoryId, out _))
            .Select(categoryId => (CategoryId: categoryId, Category: categories[categoryId]))
            .Where(item => item.Category is not null)
            .ToArray();

        foreach (var (categoryId, category) in directCategories)
        {
            AddCategoryEvidence(
                category.CategoryName,
                LiveChannelEvidenceSource.DirectCategory,
                categoryId,
                hierarchyDepth: null,
                evidence,
                languageEvidence);
        }

        foreach (var ancestor in GetAncestors(directCategories, categories))
        {
            AddCategoryEvidence(
                ancestor.Category.CategoryName,
                LiveChannelEvidenceSource.AncestorCategory,
                ancestor.CategoryId,
                ancestor.HierarchyDepth,
                evidence,
                languageEvidence);
        }

        AddNameEvidence(entry.Name, evidence, languageEvidence);

        if (entry.IsAdult)
        {
            evidence.Add(
                new LiveChannelClassificationEvidence(
                    LiveChannelEvidenceDimension.Adult,
                    LiveChannelEvidenceSource.ProviderAdultFlag,
                    LiveChannelEvidenceMatchType.ProviderFlag,
                    "ADULT"));
        }

        var languages = languageEvidence
            .Select(item => GetLanguage(item.CanonicalMarker))
            .Distinct()
            .ToArray();
        var hasLanguageConflict = languages.Length > 1;
        if (hasLanguageConflict)
        {
            evidence.AddRange(
                languageEvidence.Select(item => item with
                {
                    Dimension = LiveChannelEvidenceDimension.LanguageConflict,
                    MatchType = LiveChannelEvidenceMatchType.LanguageConflict,
                }));
        }

        var language = languages.Length == 1
            ? languages[0]
            : LiveChannelLanguage.Unknown;

        return new LiveChannelClassification(
            language,
            evidence.Any(item => item.Dimension == LiveChannelEvidenceDimension.Sport),
            evidence.Any(item => item.Dimension == LiveChannelEvidenceDimension.Adult),
            hasLanguageConflict,
            evidence);
    }

    private static IEnumerable<int> GetDirectCategoryIds(LiveChannelCatalogEntry entry)
    {
        var ids = new HashSet<int>();
        if (entry.CategoryId.HasValue)
        {
            ids.Add(entry.CategoryId.Value);
        }

        if (entry.CategoryIds is not null)
        {
            foreach (var categoryId in entry.CategoryIds)
            {
                ids.Add(categoryId);
            }
        }

        return ids.OrderBy(categoryId => categoryId);
    }

    private static AncestorCategory[] GetAncestors(
        IReadOnlyList<(int CategoryId, LiveChannelCatalogCategory Category)> directCategories,
        IReadOnlyDictionary<int, LiveChannelCatalogCategory> categories)
    {
        var ancestors = new Dictionary<int, AncestorCategory>();
        foreach (var (directCategoryId, directCategory) in directCategories)
        {
            var visited = new HashSet<int> { directCategoryId };
            var parentId = directCategory.ParentId;
            var depth = 1;
            while (parentId.HasValue && visited.Add(parentId.Value))
            {
                if (!categories.TryGetValue(parentId.Value, out var parent) || parent is null)
                {
                    break;
                }

                if (!ancestors.TryGetValue(parentId.Value, out var existing)
                    || depth < existing.HierarchyDepth)
                {
                    ancestors[parentId.Value] = new AncestorCategory(parentId.Value, parent, depth);
                }

                parentId = parent.ParentId;
                depth++;
            }
        }

        return ancestors.Values
            .OrderBy(item => item.HierarchyDepth)
            .ThenBy(item => item.CategoryId)
            .ToArray();
    }

    private static void AddCategoryEvidence(
        string? categoryName,
        LiveChannelEvidenceSource source,
        int categoryId,
        int? hierarchyDepth,
        ICollection<LiveChannelClassificationEvidence> evidence,
        ICollection<LiveChannelClassificationEvidence> languageEvidence)
    {
        var tokens = Tokenize(categoryName);
        AddLanguageEvidence(
            categoryName,
            tokens,
            source,
            allowAliases: true,
            categoryId: categoryId,
            hierarchyDepth: hierarchyDepth,
            evidence: evidence,
            languageEvidence: languageEvidence);
        AddSportEvidence(tokens, source, categoryId, hierarchyDepth, evidence);
        AddAdultEvidence(tokens, source, categoryId, hierarchyDepth, evidence);
    }

    private static void AddNameEvidence(
        string? name,
        ICollection<LiveChannelClassificationEvidence> evidence,
        ICollection<LiveChannelClassificationEvidence> languageEvidence)
    {
        var tokens = Tokenize(name);
        AddLanguageEvidence(
            name,
            tokens,
            LiveChannelEvidenceSource.ChannelName,
            allowAliases: false,
            categoryId: null,
            hierarchyDepth: null,
            evidence: evidence,
            languageEvidence: languageEvidence);
        AddSportEvidence(
            tokens,
            LiveChannelEvidenceSource.ChannelName,
            categoryId: null,
            hierarchyDepth: null,
            evidence);
    }

    private static void AddLanguageEvidence(
        string? text,
        IReadOnlyList<Token> tokens,
        LiveChannelEvidenceSource source,
        bool allowAliases,
        int? categoryId,
        int? hierarchyDepth,
        ICollection<LiveChannelClassificationEvidence> evidence,
        ICollection<LiveChannelClassificationEvidence> languageEvidence)
    {
        for (var index = 0; index < tokens.Count; index++)
        {
            if (allowAliases && TryGetLanguageAlias(tokens[index].Value, out var aliasLanguage))
            {
                AddLanguageSignal(
                    aliasLanguage,
                    LiveChannelEvidenceMatchType.LanguageAlias,
                    source,
                    categoryId,
                    hierarchyDepth,
                    evidence,
                    languageEvidence);
            }
            else if (TryGetLanguageCode(tokens[index].Value, out var codeLanguage)
                && IsLanguageCodeMarker(text, tokens, index))
            {
                AddLanguageSignal(
                    codeLanguage,
                    LiveChannelEvidenceMatchType.LanguageCode,
                    source,
                    categoryId,
                    hierarchyDepth,
                    evidence,
                    languageEvidence);
            }
        }
    }

    private static void AddLanguageSignal(
        LiveChannelLanguage language,
        LiveChannelEvidenceMatchType matchType,
        LiveChannelEvidenceSource source,
        int? categoryId,
        int? hierarchyDepth,
        ICollection<LiveChannelClassificationEvidence> evidence,
        ICollection<LiveChannelClassificationEvidence> languageEvidence)
    {
        var item = new LiveChannelClassificationEvidence(
            LiveChannelEvidenceDimension.Language,
            source,
            matchType,
            language.ToString(),
            categoryId,
            hierarchyDepth);
        evidence.Add(item);
        languageEvidence.Add(item);
    }

    private static bool IsLanguageCodeMarker(string? text, IReadOnlyList<Token> tokens, int index)
    {
        if (text is null || tokens.Count == 1)
        {
            return true;
        }

        var token = tokens[index];
        var before = text[..token.Start].TrimEnd();
        var after = text[token.End..].TrimStart();
        if ((before.EndsWith('[') && after.StartsWith(']'))
            || (before.EndsWith('(') && after.StartsWith(')')))
        {
            return true;
        }

        if (index < tokens.Count - 1
            && HasQualifierSeparator(text.AsSpan(token.End, tokens[index + 1].Start - token.End)))
        {
            return true;
        }

        if (index == 0
            && IsUppercaseAsciiToken(text.AsSpan(token.Start, token.End - token.Start))
            && HasWhitespaceSeparator(text.AsSpan(token.End, tokens[index + 1].Start - token.End)))
        {
            return true;
        }

        if (index > 0
            && HasQualifierSeparator(text.AsSpan(tokens[index - 1].End, token.Start - tokens[index - 1].End)))
        {
            return true;
        }

        return (index == 0 && IsSportContextToken(tokens[index + 1].Value))
            || (index == tokens.Count - 1 && IsSportContextToken(tokens[index - 1].Value));
    }

    private static bool HasQualifierSeparator(ReadOnlySpan<char> gap)
    {
        foreach (var character in gap)
        {
            if (character is ':' or '|' or '-' or '\u2013' or '\u2014')
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasWhitespaceSeparator(ReadOnlySpan<char> gap)
    {
        if (gap.IsEmpty)
        {
            return false;
        }

        foreach (var character in gap)
        {
            if (!char.IsWhiteSpace(character))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsUppercaseAsciiToken(ReadOnlySpan<char> token)
    {
        if (token.Length != 2)
        {
            return false;
        }

        return char.IsAsciiLetterUpper(token[0]) && char.IsAsciiLetterUpper(token[1]);
    }

    private static bool IsSportContextToken(string token)
        => token is "sport" or "sports" or "sky" or "dazn" or "espn" or "eurosport";

    private static bool TryGetLanguageAlias(string token, out LiveChannelLanguage language)
    {
        language = token switch
        {
            "deutsch" or "german" => LiveChannelLanguage.DE,
            "english" => LiveChannelLanguage.EN,
            "francais" or "french" => LiveChannelLanguage.FR,
            "italiano" or "italian" => LiveChannelLanguage.IT,
            _ => LiveChannelLanguage.Unknown,
        };
        return language != LiveChannelLanguage.Unknown;
    }

    private static bool TryGetLanguageCode(string token, out LiveChannelLanguage language)
    {
        language = token switch
        {
            "de" => LiveChannelLanguage.DE,
            "en" => LiveChannelLanguage.EN,
            "fr" => LiveChannelLanguage.FR,
            "it" => LiveChannelLanguage.IT,
            _ => LiveChannelLanguage.Unknown,
        };
        return language != LiveChannelLanguage.Unknown;
    }

    private static LiveChannelLanguage GetLanguage(string canonicalMarker)
        => canonicalMarker switch
        {
            "DE" => LiveChannelLanguage.DE,
            "EN" => LiveChannelLanguage.EN,
            "FR" => LiveChannelLanguage.FR,
            "IT" => LiveChannelLanguage.IT,
            _ => LiveChannelLanguage.Unknown,
        };

    private static void AddSportEvidence(
        IReadOnlyList<Token> tokens,
        LiveChannelEvidenceSource source,
        int? categoryId,
        int? hierarchyDepth,
        ICollection<LiveChannelClassificationEvidence> evidence)
    {
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index].Value;
            if (TryGetGenericSportMarker(token, out var marker))
            {
                evidence.Add(
                    new LiveChannelClassificationEvidence(
                        LiveChannelEvidenceDimension.Sport,
                        source,
                        LiveChannelEvidenceMatchType.GenericSportToken,
                        marker,
                        categoryId,
                        hierarchyDepth));
            }

            if (token is "sky" && index + 1 < tokens.Count)
            {
                var next = tokens[index + 1].Value;
                if (next is "sport" or "sports")
                {
                    evidence.Add(
                        new LiveChannelClassificationEvidence(
                            LiveChannelEvidenceDimension.Sport,
                            source,
                            LiveChannelEvidenceMatchType.SportsBrand,
                            next == "sport" ? "SKY_SPORT" : "SKY_SPORTS",
                            categoryId,
                            hierarchyDepth));
                }
            }

            if (TryGetSportsBrand(token, out var brand))
            {
                evidence.Add(
                    new LiveChannelClassificationEvidence(
                        LiveChannelEvidenceDimension.Sport,
                        source,
                        LiveChannelEvidenceMatchType.SportsBrand,
                        brand,
                        categoryId,
                        hierarchyDepth));
            }

            if (token == "formula"
                && index + 1 < tokens.Count
                && tokens[index + 1].Value == "1")
            {
                evidence.Add(
                    new LiveChannelClassificationEvidence(
                        LiveChannelEvidenceDimension.Sport,
                        source,
                        LiveChannelEvidenceMatchType.GenericSportToken,
                        "FORMULA 1",
                        categoryId,
                        hierarchyDepth));
            }
        }
    }

    private static bool TryGetGenericSportMarker(string token, out string marker)
    {
        marker = token switch
        {
            "sport" => "SPORT",
            "sports" => "SPORTS",
            "football" => "FOOTBALL",
            "soccer" => "SOCCER",
            "basketball" => "BASKETBALL",
            "hockey" => "HOCKEY",
            "motorsport" => "MOTORSPORT",
            "boxing" => "BOXING",
            "ufc" => "UFC",
            "f1" => "F1",
            _ => string.Empty,
        };
        return marker.Length > 0;
    }

    private static bool TryGetSportsBrand(string token, out string brand)
    {
        brand = token switch
        {
            "dazn" => "DAZN",
            "espn" => "ESPN",
            "eurosport" => "EUROSPORT",
            "skysport" => "SKY_SPORT",
            "skysports" => "SKY_SPORTS",
            _ => string.Empty,
        };
        return brand.Length > 0;
    }

    private static void AddAdultEvidence(
        IReadOnlyList<Token> tokens,
        LiveChannelEvidenceSource source,
        int categoryId,
        int? hierarchyDepth,
        ICollection<LiveChannelClassificationEvidence> evidence)
    {
        foreach (var token in tokens)
        {
            if (token.Value is "adult" or "adults" or "xxx" or "erotik" or "erotic" or "porn")
            {
                evidence.Add(
                    new LiveChannelClassificationEvidence(
                        LiveChannelEvidenceDimension.Adult,
                        source,
                        LiveChannelEvidenceMatchType.AdultToken,
                        token.Value.ToUpperInvariant(),
                        categoryId,
                        hierarchyDepth));
            }
        }
    }

    private static IReadOnlyList<Token> Tokenize(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return Array.Empty<Token>();
        }

        var tokens = new List<Token>();
        var builder = new StringBuilder();
        var tokenStart = -1;
        var characterOffset = 0;

        foreach (var rune in value.EnumerateRunes())
        {
            var runeLength = rune.Utf16SequenceLength;
            var category = Rune.GetUnicodeCategory(rune);
            if (Rune.IsLetterOrDigit(rune))
            {
                if (tokenStart < 0)
                {
                    tokenStart = characterOffset;
                }

                AppendNormalizedRune(builder, rune);
            }
            else if (IsCombiningMark(category) && tokenStart >= 0)
            {
                AppendNormalizedRune(builder, rune);
            }
            else
            {
                AddToken(tokens, builder, tokenStart, characterOffset);
                tokenStart = -1;
            }

            characterOffset += runeLength;
        }

        AddToken(tokens, builder, tokenStart, characterOffset);
        return tokens;
    }

    private static void AppendNormalizedRune(StringBuilder builder, Rune rune)
    {
        foreach (var normalizedRune in rune.ToString().Normalize(NormalizationForm.FormD).EnumerateRunes())
        {
            if (!IsCombiningMark(Rune.GetUnicodeCategory(normalizedRune)))
            {
                builder.Append(Rune.ToLowerInvariant(normalizedRune).ToString());
            }
        }
    }

    private static bool IsCombiningMark(UnicodeCategory category)
        => category is UnicodeCategory.NonSpacingMark
            or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark;

    private static void AddToken(List<Token> tokens, StringBuilder builder, int tokenStart, int tokenEnd)
    {
        if (tokenStart >= 0)
        {
            tokens.Add(new Token(builder.ToString(), tokenStart, tokenEnd));
            builder.Clear();
        }
    }

    private readonly record struct Token(string Value, int Start, int End);

    private sealed record AncestorCategory(
        int CategoryId,
        LiveChannelCatalogCategory Category,
        int HierarchyDepth);
}
