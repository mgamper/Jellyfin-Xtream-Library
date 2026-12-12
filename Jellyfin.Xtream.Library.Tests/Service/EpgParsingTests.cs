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
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public class EpgParsingTests
{
    [Theory]
    [InlineData("20240522100000 +0200", 1716364800)]
    [InlineData("20240522100000 +02:00", 1716364800)]
    [InlineData("202405221000 +0000", 1716372000)]
    [InlineData("20240522 +0000", 1716336000)]
    [InlineData("20240522100000", 1716372000)] // Defaults to +0000
    [InlineData("20240522100000 -0500", 1716390000)]
    [InlineData("20240522100000 -05:00", 1716390000)]
    [InlineData("20240522100000 +1400", 1716321600)]
    [InlineData("20240522100000 +14:00", 1716321600)]
    [InlineData("20240522100000 -1400", 1716422400)]
    [InlineData("20240522100000 -14:00", 1716422400)]
    [InlineData("20240229000000", 1709164800)]
    public void TryParseXmltvTime_HandlesVariousFormats(string input, long expectedUnix)
    {
        var result = LiveTvService.TryParseXmltvTime(input, out var unixSeconds);

        result.Should().BeTrue();
        unixSeconds.Should().Be(expectedUnix);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("202405")]
    [InlineData("202405221000001")]
    [InlineData("2024aa22100000")]
    [InlineData(" 20240522100000")]
    [InlineData("20240522100000 ")]
    [InlineData("20240522100000  +0200")]
    [InlineData("20240522100000 +0200 ")]
    [InlineData("20230229000000")]
    [InlineData("20240001000000")]
    [InlineData("20241301000000")]
    [InlineData("20240100000000")]
    [InlineData("20240431000000")]
    [InlineData("20240101240000")]
    [InlineData("20240101006000")]
    [InlineData("20240101000060")]
    [InlineData("20240522100000 Z")]
    [InlineData("20240522100000 UTC")]
    [InlineData("20240522100000 +ab00")]
    [InlineData("20240522100000 +020")]
    [InlineData("20240522100000 +02:0")]
    [InlineData("20240522100000 +0200garbage")]
    [InlineData("20240522100000 +0:2:0:0")]
    [InlineData("20240522100000 +0160")]
    [InlineData("20240522100000 +1401")]
    [InlineData("20240522100000 -1401")]
    [InlineData("20240522100000 +1500")]
    [InlineData("20240522100000 -1500")]
    [InlineData("00010101000000 +1400")]
    [InlineData("99991231235959 -1400")]
    [InlineData("２０２４０５２２１０００００ +0000")]
    public void TryParseXmltvTime_RejectsInvalidInputWithoutThrowing(string? input)
    {
        bool result = true;
        long seconds = -1;
        Action parse = () => result = LiveTvService.TryParseXmltvTime(input, out seconds);

        parse.Should().NotThrow();
        result.Should().BeFalse();
        seconds.Should().Be(0);
    }
}
