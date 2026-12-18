using System.Security.Cryptography;

namespace KeyLink.Network;

internal static class DiscoveryProbe
{
    internal const int RequestSize = 256;
    private const int TokenSize = 16;
    private const int HeaderSize = 8 + TokenSize;
    private static ReadOnlySpan<byte> RequestPrefix => "KLDS1Q\0\0"u8;
    private static ReadOnlySpan<byte> ReplyPrefix => "KLDS1R\0\0"u8;

    internal static byte[] CreateRequest()
    {
        var packet = new byte[RequestSize];
        RequestPrefix.CopyTo(packet);
        RandomNumberGenerator.Fill(packet.AsSpan(RequestPrefix.Length, TokenSize));
        return packet;
    }

    internal static bool IsRequest(ReadOnlySpan<byte> packet) =>
        packet.Length == RequestSize && packet.StartsWith(RequestPrefix)
        && !packet[HeaderSize..].ContainsAnyExcept((byte)0);

    internal static byte[]? CreateReply(ReadOnlySpan<byte> request, ReadOnlySpan<byte> beacon)
    {
        if (HeaderSize + beacon.Length > RequestSize) return null;
        var packet = new byte[HeaderSize + beacon.Length];
        ReplyPrefix.CopyTo(packet);
        request[RequestPrefix.Length..HeaderSize].CopyTo(packet.AsSpan(ReplyPrefix.Length));
        beacon.CopyTo(packet.AsSpan(HeaderSize));
        return packet;
    }

    internal static ReadOnlySpan<byte> ReadReply(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> request) =>
        packet.Length is > HeaderSize and <= RequestSize && packet.StartsWith(ReplyPrefix)
        && packet[ReplyPrefix.Length..HeaderSize].SequenceEqual(request[RequestPrefix.Length..HeaderSize])
            ? packet[HeaderSize..] : [];
}
