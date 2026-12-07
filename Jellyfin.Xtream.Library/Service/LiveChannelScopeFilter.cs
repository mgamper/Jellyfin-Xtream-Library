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
using Jellyfin.Xtream.Library.Client.Models;

namespace Jellyfin.Xtream.Library.Service;

internal static class LiveChannelScopeFilter
{
    internal static List<LiveStreamInfo> Apply(
        IEnumerable<LiveStreamInfo> channels,
        LiveChannelSelectionMode mode,
        int[]? selectedCategoryIds,
        int[]? excludedStreamIds,
        bool includeAdultChannels)
    {
        ArgumentNullException.ThrowIfNull(channels);

        var selectedCategories = new HashSet<int>(selectedCategoryIds ?? Array.Empty<int>());
        var excludedStreams = new HashSet<int>(excludedStreamIds ?? Array.Empty<int>());
        var result = new List<LiveStreamInfo>();

        foreach (var channel in channels)
        {
            if (!includeAdultChannels && channel.IsAdult)
            {
                continue;
            }

            if (mode == LiveChannelSelectionMode.IncludeAll)
            {
                result.Add(channel);
                continue;
            }

            if (excludedStreams.Contains(channel.StreamId))
            {
                continue;
            }

            var belongsToSelectedCategory =
                (channel.CategoryId is int categoryId && selectedCategories.Contains(categoryId))
                || (channel.CategoryIds?.Any(selectedCategories.Contains) ?? false);

            if (mode == LiveChannelSelectionMode.ExcludeSelected)
            {
                if (!belongsToSelectedCategory)
                {
                    result.Add(channel);
                }

                continue;
            }

            if (belongsToSelectedCategory)
            {
                result.Add(channel);
            }
        }

        return result;
    }

    internal static List<LiveStreamInfo> Apply(IEnumerable<LiveStreamInfo> channels, PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return Apply(
            channels,
            config.LiveChannelMode,
            config.SelectedLiveCategoryIds,
            config.ExcludedLiveStreamIds,
            config.IncludeAdultChannels);
    }
}
