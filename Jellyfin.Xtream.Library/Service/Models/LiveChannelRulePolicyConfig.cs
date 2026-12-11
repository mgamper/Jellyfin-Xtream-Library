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
using System.Collections.ObjectModel;
using System.Linq;
using LiveChannelLanguage = Jellyfin.Xtream.Library.Service.Models.LiveChannelClassification.LiveChannelLanguage;

namespace Jellyfin.Xtream.Library.Service.Models;

/// <summary>
/// Immutable normalized effective configuration for the pure Live TV rule engine.
/// </summary>
internal sealed class LiveChannelRulePolicyConfig : IEquatable<LiveChannelRulePolicyConfig>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="LiveChannelRulePolicyConfig"/> class.
    /// </summary>
    /// <param name="enabled">Whether rules are enabled.</param>
    /// <param name="includeAdultChannels">Whether adult evidence is eligible for language rules.</param>
    /// <param name="preferredLanguages">Preferred languages.</param>
    /// <param name="sportExceptionLanguages">Languages that are allowed for sport channels.</param>
    /// <param name="unknownBehavior">Behavior for unknown/conflicting language evidence.</param>
    internal LiveChannelRulePolicyConfig(
        bool enabled,
        bool includeAdultChannels,
        IEnumerable<LiveChannelLanguage> preferredLanguages,
        IEnumerable<LiveChannelLanguage> sportExceptionLanguages,
        UnknownLanguageBehavior unknownBehavior)
    {
        ArgumentNullException.ThrowIfNull(preferredLanguages);
        ArgumentNullException.ThrowIfNull(sportExceptionLanguages);
        if (unknownBehavior != UnknownLanguageBehavior.Keep
            && unknownBehavior != UnknownLanguageBehavior.Exclude)
        {
            throw new ArgumentOutOfRangeException(
                nameof(unknownBehavior),
                unknownBehavior,
                "Unknown language behavior must be a defined value.");
        }

        Enabled = enabled;
        IncludeAdultChannels = includeAdultChannels;
        PreferredLanguages = Canonicalize(preferredLanguages);
        SportExceptionLanguages = Canonicalize(sportExceptionLanguages);
        UnknownBehavior = unknownBehavior;
    }

    /// <summary>
    /// How unknown and conflicting channel-language evidence is handled.
    /// </summary>
    internal enum UnknownLanguageBehavior
    {
        Keep,
        Exclude,
    }

    /// <summary>
    /// Gets a value indicating whether rules are enabled.
    /// </summary>
    internal bool Enabled { get; }

    /// <summary>
    /// Gets a value indicating whether adult evidence is eligible for language rules.
    /// </summary>
    internal bool IncludeAdultChannels { get; }

    /// <summary>
    /// Gets the canonical preferred language list.
    /// </summary>
    internal IReadOnlyList<LiveChannelLanguage> PreferredLanguages { get; }

    /// <summary>
    /// Gets the canonical sport-exception language list.
    /// </summary>
    internal IReadOnlyList<LiveChannelLanguage> SportExceptionLanguages { get; }

    /// <summary>
    /// Gets the unknown/conflict behavior.
    /// </summary>
    internal UnknownLanguageBehavior UnknownBehavior { get; }

    /// <summary>
    /// Creates the MVP default effective policy.
    /// </summary>
    /// <returns>The default policy configuration.</returns>
    internal static LiveChannelRulePolicyConfig CreateDefault()
        => new(
            enabled: false,
            includeAdultChannels: false,
            preferredLanguages: [LiveChannelLanguage.DE],
            sportExceptionLanguages:
            [
                LiveChannelLanguage.DE,
                LiveChannelLanguage.EN,
                LiveChannelLanguage.FR,
                LiveChannelLanguage.IT,
            ],
            unknownBehavior: UnknownLanguageBehavior.Keep);

    /// <inheritdoc />
    public bool Equals(LiveChannelRulePolicyConfig? other)
        => other is not null
            && Enabled == other.Enabled
            && IncludeAdultChannels == other.IncludeAdultChannels
            && UnknownBehavior == other.UnknownBehavior
            && PreferredLanguages.SequenceEqual(other.PreferredLanguages)
            && SportExceptionLanguages.SequenceEqual(other.SportExceptionLanguages);

    /// <inheritdoc />
    public override bool Equals(object? obj)
        => obj is LiveChannelRulePolicyConfig other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        HashCode hash = default;
        hash.Add(Enabled);
        hash.Add(IncludeAdultChannels);
        hash.Add(UnknownBehavior);
        foreach (var language in PreferredLanguages)
        {
            hash.Add(language);
        }

        foreach (var language in SportExceptionLanguages)
        {
            hash.Add(language);
        }

        return hash.ToHashCode();
    }

    private static ReadOnlyCollection<LiveChannelLanguage> Canonicalize(
        IEnumerable<LiveChannelLanguage> languages)
    {
        var permitted = new[]
        {
            LiveChannelLanguage.DE,
            LiveChannelLanguage.EN,
            LiveChannelLanguage.FR,
            LiveChannelLanguage.IT,
        };
        var supplied = new HashSet<LiveChannelLanguage>(languages);
        return Array.AsReadOnly(
            permitted
                .Where(supplied.Contains)
                .ToArray());
    }
}
