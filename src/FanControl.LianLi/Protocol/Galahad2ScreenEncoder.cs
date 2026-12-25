using System;
using System.Collections.Generic;

namespace FanControl.LianLi.Protocol;

/// <summary>
/// Pure encoder for the Galahad II Vision LCD's screen commands. They go out as "B packets", whole
/// 1024-byte output reports with report id 0x02, or as "C packets", 512-byte ones with report id 0x03:
/// the same 11-byte header, then up to 1013 or 501 bytes of payload each, a longer payload split across
/// as many packets as it takes. The ring's colors use B packets. A JPEG uses C packets, on trial since the
/// cooler hung on USB in the middle of frames sent as B packets. 0x0E SendJpeg shows one JPEG on
/// the screen; its payload is the JPEG itself, with no header or flag of its own. The screen keeps
/// the last frame it was sent (measured on 0x7395, firmware 1.6: five minutes and more); it does not go
/// back to its own display by itself, and what a power cut leaves was not measured. No I/O and no state.
/// </summary>
internal static class Galahad2ScreenEncoder {
    /// <summary>The length of every B packet: the Vision's whole output report.</summary>
    public const int PacketLength = 1024;

    /// <summary>The length of a C packet, report 0x03 (the transport pads every write to the longest report).</summary>
    public const int SmallPacketLength = 512;

    /// <summary>The header in front of each packet's payload.</summary>
    public const int HeaderLength = 11;

    /// <summary>The most payload one B packet carries.</summary>
    public const int MaximumChunkLength = PacketLength - HeaderLength;

    /// <summary>The most payload one C packet carries.</summary>
    public const int MaximumSmallChunkLength = SmallPacketLength - HeaderLength;

    /// <summary>
    /// The largest JPEG encoded, the screen pipe's own limit (256 KiB): a 480x480 frame is 20 to 60 KB,
    /// so anything near this is not a frame for this screen.
    /// </summary>
    public const int MaximumJpegLength = 256 * 1024;

    // Report id of the B packets (L-Connect's BCommandPacket), and the only two B commands the plugin
    // sends: SendJpeg, and SetLedColors (the screen ring's direct look, from Galahad2RingEncoder).
    private const byte ReportId = 0x02;
    private const byte SmallReportId = 0x03;
    private const byte SendJpegCommand = 0x0E;
    private const byte SetLedColorsCommand = 0x14;

    /// <summary>
    /// The C packets of 0x0E SendJpeg for <paramref name="jpeg"/>, in the order they are written: one
    /// per 501 bytes, the last one holding what is left.
    /// </summary>
    public static IReadOnlyList<byte[]> EncodeJpeg(byte[] jpeg) {
        if (jpeg is null) {
            throw new ArgumentNullException(nameof(jpeg));
        }

        if (jpeg.Length > MaximumJpegLength) {
            throw new ArgumentException("A JPEG for the screen is at most 256 KiB.", nameof(jpeg));
        }

        if (jpeg.Length == 0) {
            throw new ArgumentException("A JPEG for the screen is at least one byte.", nameof(jpeg));
        }

        return Split(SmallReportId, SmallPacketLength, SendJpegCommand, jpeg);
    }

    /// <summary>
    /// The B packets that carry <paramref name="payload"/> for <paramref name="command"/>. Every packet
    /// repeats the payload's whole length and numbers itself from 0; a payload is at least one byte,
    /// since no command the plugin sends this way has none. <paramref name="command"/> is 0x0E
    /// SendJpeg or 0x14 SetLedColors: any other byte throws, so no computed or decoded value can
    /// reach the cooler's other B commands through here.
    /// </summary>
    public static IReadOnlyList<byte[]> EncodeCommand(byte command, byte[] payload) {
        if (command != SendJpegCommand && command != SetLedColorsCommand) {
            throw new ArgumentOutOfRangeException(nameof(command), command, "Only 0x0E SendJpeg and 0x14 SetLedColors are sent as B commands.");
        }

        if (payload is null) {
            throw new ArgumentNullException(nameof(payload));
        }

        if (payload.Length == 0) {
            throw new ArgumentException("A B command carries at least one byte.", nameof(payload));
        }

        return Split(ReportId, PacketLength, command, payload);
    }

    private static List<byte[]> Split(byte reportId, int packetLength, byte command, byte[] payload) {
        int chunk = packetLength - HeaderLength;
        int count = (payload.Length + chunk - 1) / chunk;
        var packets = new List<byte[]>(count);
        for (int number = 0; number < count; number++) {
            int offset = number * chunk;
            int length = Math.Min(chunk, payload.Length - offset);
            var packet = new byte[packetLength];
            packet[0] = reportId;
            packet[1] = command;
            packet[2] = (byte)(payload.Length >> 24); // bytes 2-5: the whole payload's length, big-endian
            packet[3] = (byte)(payload.Length >> 16);
            packet[4] = (byte)(payload.Length >> 8);
            packet[5] = (byte)payload.Length;
            packet[6] = (byte)(number >> 16);         // bytes 6-8: this packet's number from 0, big-endian
            packet[7] = (byte)(number >> 8);
            packet[8] = (byte)number;
            packet[9] = (byte)(length >> 8);          // bytes 9-10: the payload bytes in this packet, big-endian
            packet[10] = (byte)length;
            Array.Copy(payload, offset, packet, HeaderLength, length); // the rest stays zero
            packets.Add(packet);
        }

        return packets;
    }
}
