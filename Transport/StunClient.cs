using System.Net;
using System.Security.Cryptography;

namespace BTD6CoopP2P.Transport;

/// <summary>
/// Minimal RFC 5389 STUN-klient for å finne vår offentlige NAT-IP og port
/// på nøyaktig samme UDP-socket som brukes til P2P (muliggjør automatisk UDP hole punching).
/// </summary>
public static class StunClient
{
    private const ushort BindingRequest = 0x0001;
    private const ushort BindingSuccessResponse = 0x0101;
    private const uint MagicCookie = 0x2112A442;
    private const ushort AttrMappedAddress = 0x0001;
    private const ushort AttrXorMappedAddress = 0x0020;

    public static readonly (string Host, int Port)[] DefaultServers =
    {
        ("stun.l.google.com", 19302),
        ("stun1.l.google.com", 19302),
        ("stun.cloudflare.com", 3478)
    };

    public static byte[] CreateBindingRequest()
    {
        var req = new byte[20];
        // Type: Binding Request (0x0001)
        req[0] = (byte)(BindingRequest >> 8);
        req[1] = (byte)(BindingRequest & 0xFF);
        // Length: 0
        req[2] = 0;
        req[3] = 0;
        // Magic Cookie: 0x2112A442
        req[4] = 0x21;
        req[5] = 0x12;
        req[6] = 0xA4;
        req[7] = 0x42;
        // 12-byte random Transaction ID
        RandomNumberGenerator.Fill(req.AsSpan(8, 12));
        return req;
    }

    public static bool IsStunPacket(byte[] buffer)
    {
        if (buffer.Length < 20) return false;
        return buffer[4] == 0x21 && buffer[5] == 0x12 && buffer[6] == 0xA4 && buffer[7] == 0x42;
    }

    public static bool TryParseBindingResponse(byte[] buffer, out IPEndPoint? mappedEndPoint)
    {
        mappedEndPoint = null;
        if (!IsStunPacket(buffer)) return false;

        ushort msgType = (ushort)((buffer[0] << 8) | buffer[1]);
        if (msgType != BindingSuccessResponse) return false;

        int msgLen = (buffer[2] << 8) | buffer[3];
        int end = Math.Min(buffer.Length, 20 + msgLen);
        int offset = 20;

        while (offset + 4 <= end)
        {
            ushort attrType = (ushort)((buffer[offset] << 8) | buffer[offset + 1]);
            ushort attrLen = (ushort)((buffer[offset + 2] << 8) | buffer[offset + 3]);
            offset += 4;

            if (offset + attrLen > end) break;

            if (attrType == AttrXorMappedAddress && attrLen >= 8 && buffer[offset + 1] == 0x01) // IPv4
            {
                ushort xPort = (ushort)((buffer[offset + 2] << 8) | buffer[offset + 3]);
                int port = xPort ^ (int)(MagicCookie >> 16);

                var ipBytes = new byte[4];
                ipBytes[0] = (byte)(buffer[offset + 4] ^ 0x21);
                ipBytes[1] = (byte)(buffer[offset + 5] ^ 0x12);
                ipBytes[2] = (byte)(buffer[offset + 6] ^ 0xA4);
                ipBytes[3] = (byte)(buffer[offset + 7] ^ 0x42);

                mappedEndPoint = new IPEndPoint(new IPAddress(ipBytes), port);
                return true;
            }

            if (attrType == AttrMappedAddress && attrLen >= 8 && buffer[offset + 1] == 0x01) // IPv4
            {
                int port = (buffer[offset + 2] << 8) | buffer[offset + 3];
                var ipBytes = new byte[4];
                Buffer.BlockCopy(buffer, offset + 4, ipBytes, 0, 4);
                mappedEndPoint = new IPEndPoint(new IPAddress(ipBytes), port);
                return true;
            }

            // STUN-attributter er 4-byte aligned
            offset += (attrLen + 3) & ~3;
        }

        return false;
    }
}
