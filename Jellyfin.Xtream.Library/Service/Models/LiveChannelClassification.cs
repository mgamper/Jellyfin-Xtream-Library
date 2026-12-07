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
using System.Linq;

namespace Jellyfin.Xtream.Library.Service.Models;

/// <summary>
/// Immutable classification signals for one raw provider channel.
/// </summary>
internal sealed class LiveChannelClassification : IEquatable<LiveChannelClassification>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="LiveChannelClassification"/> class.
    /// </summary>
    /// <param name="language">The single supported language, or unknown.</param>
    /// <param name="isSport">Whether sport evidence was found.</param>
    /// <param name="hasAdultEvidence">Whether adult evidence was found.</param>
    /// <param name="hasLanguageConflict">Whether multiple languages were found.</param>
    /// <param name="evidence">The classification evidence.</param>
    internal LiveChannelClassification(
        LiveChannelLanguage language,
        bool isSport,
        bool hasAdultEvidence,
        bool hasLanguageConflict,
        IEnumerable<LiveChannelClassificationEvidence> evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);

        Language = language;
        IsSport = isSport;
        HasAdultEvidence = hasAdultEvidence;
        HasLanguageConflict = hasLanguageConflict;
        Evidence = Array.AsReadOnly(
            evidence
                .Distinct()
                .OrderBy(item => item.Dimension)
                .ThenBy(item => item.Source)
                .ThenBy(item => item.MatchType)
                .ThenBy(item => item.CategoryId.HasValue)
                .ThenBy(item => item.CategoryId.GetValueOrDefault())
                .ThenBy(item => item.HierarchyDepth.HasValue)
                .ThenBy(item => item.HierarchyDepth.GetValueOrDefault())
                .ThenBy(item => item.CanonicalMarker, StringComparer.Ordinal)
                .ToArray());
    }

    /// <summary>
    /// A language explicitly identified from a provider's raw Live TV listing.
    /// </summary>
    internal enum LiveChannelLanguage
    {
        Unknown,
        DE,
        EN,
        FR,
        IT,
        Other,
    }

    /// <summary>
    /// The classification dimension described by one piece of evidence.
    /// </summary>
    internal enum LiveChannelEvidenceDimension
    {
        Language,
        Sport,
        Adult,
        LanguageConflict,
    }

    /// <summary>
    /// The raw listing location from which evidence was derived.
    /// </summary>
    internal enum LiveChannelEvidenceSource
    {
        DirectCategory,
        AncestorCategory,
        ChannelName,
        ProviderAdultFlag,
    }

    /// <summary>
    /// How a marker was recognized.
    /// </summary>
    internal enum LiveChannelEvidenceMatchType
    {
        LanguageAlias,
        LanguageCode,
        GenericSportToken,
        SportsBrand,
        AdultToken,
        ProviderFlag,
        LanguageConflict,
    }

    /// <summary>
    /// Gets the explicitly identified language.
    /// </summary>
    internal LiveChannelLanguage Language { get; }

    /// <summary>
    /// Gets a value indicating whether sport evidence was found.
    /// </summary>
    internal bool IsSport { get; }

    /// <summary>
    /// Gets a value indicating whether adult evidence was found.
    /// </summary>
    internal bool HasAdultEvidence { get; }

    /// <summary>
    /// Gets a value indicating whether conflicting language signals were found.
    /// </summary>
    internal bool HasLanguageConflict { get; }

    /// <summary>
    /// Gets the immutable, deterministically sorted evidence.
    /// </summary>
    internal IReadOnlyList<LiveChannelClassificationEvidence> Evidence { get; }

    /// <inheritdoc />
    public bool Equals(LiveChannelClassification? other)
        => other is not null
            && Language == other.Language
            && IsSport == other.IsSport
            && HasAdultEvidence == other.HasAdultEvidence
            && HasLanguageConflict == other.HasLanguageConflict
            && Evidence.SequenceEqual(other.Evidence);

    /// <inheritdoc />
    public override bool Equals(object? obj)
        => obj is LiveChannelClassification other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        HashCode hash = default;
        hash.Add(Language);
        hash.Add(IsSport);
        hash.Add(HasAdultEvidence);
        hash.Add(HasLanguageConflict);
        foreach (var item in Evidence)
        {
            hash.Add(item);
        }

        return hash.ToHashCode();
    }

    /// <summary>
    /// One structured and credential-free explanation of a classification.
    /// </summary>
    /// <param name="Dimension">The classification dimension.</param>
    /// <param name="Source">The raw listing source.</param>
    /// <param name="MatchType">The marker recognition type.</param>
    /// <param name="CanonicalMarker">The canonical marker, never the full source string.</param>
    /// <param name="CategoryId">The provider-local category id, when applicable.</param>
    /// <param name="HierarchyDepth">The ancestor depth, when applicable.</param>
    internal sealed record LiveChannelClassificationEvidence(
        LiveChannelEvidenceDimension Dimension,
        LiveChannelEvidenceSource Source,
        LiveChannelEvidenceMatchType MatchType,
        string CanonicalMarker,
        int? CategoryId = null,
        int? HierarchyDepth = null);
}
