using System.Linq;
using FluentAssertions;
using SharpTorrent.Torrent;
using Xunit;

namespace SharpTorrent.Tests.Torrent;

public class TorrentInfoHashTest
{
    [Theory]
    [InlineData("000102030405060708090a0b0c0d0e0f10111213")]
    [InlineData("000102030405060708090A0B0C0D0E0F10111213")]
    public void TryParse_DecodesHexInfoHashes(string value)
    {
        TorrentInfoHash.TryParse(value, out var actual).Should().BeTrue();

        actual.Should().Equal(Enumerable.Range(0, 20).Select(number => (byte)number));
    }

    [Fact]
    public void TryParse_DecodesBase32InfoHashes()
    {
        TorrentInfoHash.TryParse("AAAQEAYEAUDAOCAJBIFQYDIOB4IBCEQT", out var actual).Should().BeTrue();

        actual.Should().Equal(Enumerable.Range(0, 20).Select(number => (byte)number));
    }

    [Theory]
    [InlineData("xyz")]
    [InlineData("000102030405060708090a0b0c0d0e0f1011121g")]
    [InlineData("AAAQEAYEAUDAOCAJBIFQYDIOB4IBCEQ!")]
    public void TryParse_RejectsMalformedInfoHashes(string value)
    {
        TorrentInfoHash.TryParse(value, out var actual).Should().BeFalse();
        actual.Should().BeEmpty();
    }
}
