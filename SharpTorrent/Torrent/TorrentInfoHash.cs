namespace SharpTorrent.Torrent;

public static class TorrentInfoHash
{
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static bool TryParse(string value, out byte[] infoHash)
    {
        infoHash = [];
        if (value.Length == 40)
        {
            var decoded = new byte[20];
            for (var i = 0; i < decoded.Length; i++)
            {
                var high = HexValue(value[i * 2]);
                var low = HexValue(value[i * 2 + 1]);
                if (high < 0 || low < 0) return false;
                decoded[i] = (byte)((high << 4) | low);
            }
            infoHash = decoded;
            return true;
        }

        if (value.Length != 32) return false;

        var result = new byte[20];
        uint bitBuffer = 0;
        var bitCount = 0;
        var outputIndex = 0;
        foreach (var character in value)
        {
            var value5 = Base32Alphabet.IndexOf(char.ToUpperInvariant(character));
            if (value5 < 0) return false;

            bitBuffer = (bitBuffer << 5) | (uint)value5;
            bitCount += 5;
            if (bitCount < 8) continue;

            bitCount -= 8;
            result[outputIndex++] = (byte)(bitBuffer >> bitCount);
        }

        if (outputIndex != result.Length || bitCount != 0) return false;
        infoHash = result;
        return true;
    }

    private static int HexValue(char character)
    {
        return character switch
        {
            >= '0' and <= '9' => character - '0',
            >= 'a' and <= 'f' => character - 'a' + 10,
            >= 'A' and <= 'F' => character - 'A' + 10,
            _ => -1
        };
    }
}
