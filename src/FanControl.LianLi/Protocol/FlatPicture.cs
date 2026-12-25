using System;

namespace FanControl.LianLi.Protocol;

/// <summary>
/// Whether a JPEG is a picture of one flat colour, told without decoding it: past its first block every
/// block of such a picture is coded the same, so the scan is a few bytes repeated to the end. The black
/// picture SpaceDeck's collector ends with is one (4,211 bytes, of which all but the first 600 or so repeat
/// every four bytes); a dashboard or a photo is not. What colour it is, it does not say.
/// </summary>
internal static class FlatPicture {
    // The first block carries the colour itself and the last bytes are padded, so neither is compared.
    private const int Head = 32;
    private const int Tail = 4;

    // Eight blocks of up to 16 bytes: any size of block repeats on a byte after eight of them.
    private const int LongestPeriod = 128;

    // Fewer bytes than this repeated say nothing.
    private const int ShortestRun = 256;

    private const byte MarkerPrefix = 0xFF;
    private const byte StartOfScan = 0xDA;

    /// <summary>Whether <paramref name="jpeg"/> is one flat colour; false for anything that cannot be read.</summary>
    public static bool Is(byte[] jpeg) {
        if (jpeg is null) {
            throw new ArgumentNullException(nameof(jpeg));
        }

        int start = ScanStart(jpeg) + Head;
        int end = jpeg.Length - Tail;
        if (start < Head || end - start < LongestPeriod + ShortestRun) {
            return false;
        }

        for (int period = 1; period <= LongestPeriod; period++) {
            int at = start;
            while (at + period < end && jpeg[at] == jpeg[at + period]) {
                at++;
            }

            if (at + period == end) {
                return true;
            }
        }

        return false;
    }

    // Where the first scan's data begins, walking the segments before it; -Head when there is none.
    private static int ScanStart(byte[] jpeg) {
        int at = 2;
        while (at + 4 <= jpeg.Length && jpeg[at] == MarkerPrefix) {
            int next = at + 2 + ((jpeg[at + 2] << 8) | jpeg[at + 3]);
            if (jpeg[at + 1] == StartOfScan) {
                return next;
            }

            at = next;
        }

        return -Head;
    }
}
