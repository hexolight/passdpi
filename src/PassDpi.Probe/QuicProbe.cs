using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace PassDpi.Probe;

/// <summary>
/// Checks whether a site answers over QUIC (UDP 443) by sending one real QUIC v1 Initial packet that carries the
/// site's name (SNI), exactly what a DPI box looks at (RFC 9000/9001). It only checks for a reply; it never
/// completes a connection. Done by hand because .NET's own HTTP/3 needs msquic.dll, which the single-file
/// LocalSystem service would have to unpack into a temp folder.
/// </summary>
public static class QuicProbe
{
    private const int DatagramSize = 1200; // minimum size of a client Initial datagram
    private static readonly byte[] InitialSalt = Convert.FromHexString("38762cf7f55934b34d179ae6a4c80cadccbb7f0a");

    internal sealed record Keys(byte[] Key, byte[] Iv, byte[] Hp);

    /// <summary>True if the site replied to one of two attempts.</summary>
    public static async Task<bool> WorksAsync(string host, TimeSpan perAttempt, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(perAttempt);
            try
            {
                var ips = await System.Net.Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, cts.Token).ConfigureAwait(false);
                if (ips.Length == 0) return false;
                byte[] dcid = RandomNumberGenerator.GetBytes(8), scid = RandomNumberGenerator.GetBytes(8);
                using var udp = new UdpClient(AddressFamily.InterNetwork);
                udp.Connect(ips[0], 443);
                await udp.SendAsync(BuildInitial(host, dcid, scid), cts.Token).ConfigureAwait(false);
                while (true)
                    if (IsReply((await udp.ReceiveAsync(cts.Token).ConfigureAwait(false)).Buffer, scid)) return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* no answer in time */ }
            catch (SocketException) { /* port unreachable, DNS failure… */ }
        }
        return false;
    }

    /// <summary>A long-header packet addressed to the connection ID we picked (forged packets don't know it).</summary>
    internal static bool IsReply(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> ourScid) =>
        packet.Length > 6 + ourScid.Length && (packet[0] & 0x80) != 0 && packet[5] == ourScid.Length &&
        packet.Slice(6, ourScid.Length).SequenceEqual(ourScid);

    /// <summary>Client Initial keys (RFC 9001, section 5.2).</summary>
    internal static Keys ClientKeys(byte[] dcid)
    {
        var initial = HKDF.Extract(HashAlgorithmName.SHA256, dcid, InitialSalt);
        var client = ExpandLabel(initial, "client in", 32);
        return new Keys(ExpandLabel(client, "quic key", 16), ExpandLabel(client, "quic iv", 12), ExpandLabel(client, "quic hp", 16));
    }

    private static byte[] ExpandLabel(byte[] secret, string label, int length)
    {
        var name = Encoding.ASCII.GetBytes("tls13 " + label);
        var info = new byte[4 + name.Length];
        BinaryPrimitives.WriteUInt16BigEndian(info, (ushort)length);
        info[2] = (byte)name.Length;
        name.CopyTo(info, 3); // the last byte stays 0: empty context
        return HKDF.Expand(HashAlgorithmName.SHA256, secret, length, info);
    }

    internal static byte[] BuildInitial(string host, byte[] dcid, byte[] scid)
    {
        var hello = ClientHello(host, scid);
        var keys = ClientKeys(dcid);

        // Long header, Initial, 4-byte packet number (0), QUIC v1, connection IDs, no token.
        var header = new List<byte> { 0xC3, 0, 0, 0, 1, (byte)dcid.Length };
        header.AddRange(dcid);
        header.Add((byte)scid.Length);
        header.AddRange(scid);
        header.Add(0);
        var pnOffset = header.Count + 2;
        var payloadLength = DatagramSize - pnOffset - 4 - 16; // minus packet number and AEAD tag
        AddVarint2(header, 4 + payloadLength + 16);
        header.AddRange(new byte[4]);
        var aad = header.ToArray();

        // One CRYPTO frame (offset 0) with the ClientHello; the rest stays 0, which is PADDING.
        var frame = new List<byte> { 0x06, 0x00 };
        AddVarint2(frame, hello.Length);
        frame.AddRange(hello);
        var payload = new byte[payloadLength];
        frame.CopyTo(payload);

        // AEAD nonce = IV xor packet number, and the packet number is 0.
        var packet = new byte[DatagramSize];
        aad.CopyTo(packet, 0);
        using (var gcm = new AesGcm(keys.Key, 16))
            gcm.Encrypt(keys.Iv, payload, packet.AsSpan(aad.Length, payloadLength), packet.AsSpan(aad.Length + payloadLength, 16), aad);

        // Header protection: with a 4-byte packet number the sample is the first 16 ciphertext bytes.
        using var aes = Aes.Create();
        aes.Key = keys.Hp;
        var mask = aes.EncryptEcb(packet.AsSpan(aad.Length, 16), PaddingMode.None);
        packet[0] ^= (byte)(mask[0] & 0x0F);
        for (var i = 0; i < 4; i++) packet[pnOffset + i] ^= mask[1 + i];
        return packet;
    }

    private static byte[] ClientHello(string host, byte[] scid)
    {
        var name = Encoding.ASCII.GetBytes(host);
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var q = ecdh.ExportParameters(false).Q;
        byte[] point = [0x04, .. q.X!, .. q.Y!];

        var ext = new List<byte>();
        Extension(ext, 0x0000, [.. U16(name.Length + 3), 0, .. U16(name.Length), .. name]);   // server_name (SNI)
        Extension(ext, 0x000A, [0, 2, 0x00, 0x17]);                                           // supported_groups: P-256
        Extension(ext, 0x000D, [0, 8, 0x04, 0x03, 0x08, 0x04, 0x04, 0x01, 0x08, 0x05]);       // signature_algorithms
        Extension(ext, 0x0010, [0, 3, 2, (byte)'h', (byte)'3']);                              // ALPN: h3
        Extension(ext, 0x002B, [2, 0x03, 0x04]);                                              // supported_versions: TLS 1.3
        Extension(ext, 0x0033, [.. U16(point.Length + 4), 0x00, 0x17, .. U16(point.Length), .. point]); // key_share
        // quic_transport_parameters: initial_max_data, two stream limits, and our connection ID (required).
        Extension(ext, 0x0039, [0x04, 4, 0x80, 0x10, 0, 0, 0x08, 2, 0x40, 0x64, 0x09, 2, 0x40, 0x64, 0x0F, (byte)scid.Length, .. scid]);

        var body = new List<byte> { 0x03, 0x03 };
        body.AddRange(RandomNumberGenerator.GetBytes(32));
        body.Add(0);                                                  // empty session id
        body.AddRange([0, 6, 0x13, 0x01, 0x13, 0x02, 0x13, 0x03]);    // TLS 1.3 cipher suites
        body.AddRange([1, 0]);                                        // no compression
        body.AddRange(U16(ext.Count));
        body.AddRange(ext);
        return [0x01, (byte)(body.Count >> 16), .. U16(body.Count & 0xFFFF), .. body];
    }

    private static void Extension(List<byte> to, int type, byte[] data)
    {
        to.AddRange(U16(type));
        to.AddRange(U16(data.Length));
        to.AddRange(data);
    }

    private static byte[] U16(int v) => [(byte)(v >> 8), (byte)v];

    /// <summary>QUIC variable-length integer in its 2-byte form (values up to 16383).</summary>
    private static void AddVarint2(List<byte> to, int v) => to.AddRange([(byte)(0x40 | (v >> 8)), (byte)v]);
}
