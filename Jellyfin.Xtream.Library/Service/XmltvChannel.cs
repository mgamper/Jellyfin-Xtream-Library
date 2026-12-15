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

using System.Collections.Generic;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Represents a channel extracted from XMLTV.
/// </summary>
public class XmltvChannel
{
    /// <summary>
    /// Gets or sets the XMLTV channel ID.
    /// </summary>
    public string ChannelId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the display names (from display-name elements).
    /// </summary>
    public List<string> DisplayNames { get; set; } = new();

    /// <summary>
    /// Gets or sets a value indicating whether additional display names were omitted.
    /// </summary>
    public bool HasTruncatedDisplayNames { get; set; }

    /// <summary>
    /// Gets or sets the icon URL, if present.
    /// </summary>
    public string? IconUrl { get; set; }
}
