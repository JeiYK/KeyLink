using Google.Protobuf;

namespace KeyLink.Protocol.V2;

public static class ProtocolIds
{
    public static ByteString Encode(Guid id) => ByteString.CopyFrom(id.ToByteArray(bigEndian: true));
}
