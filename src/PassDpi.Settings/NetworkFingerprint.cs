using System.Security.Cryptography;
using System.Text;
using PassDpi.Core.Platform;

namespace PassDpi.Settings;

/// <summary>A network identity: what we hash, plus a human label we only keep in memory.</summary>
/// <param name="Partial">The same salted hash without the gateway MAC, which can't always be read.</param>
/// <param name="Complete">False if the gateway MAC or the Wi-Fi name couldn't be read (common right after connecting).</param>
public sealed record NetworkIdentity(string Hash, string Label, string Partial = "", bool Complete = true);

/// <summary>
/// Identifies "which network am I on" locally: Wi-Fi SSID (if any) + default gateway IP + gateway MAC.
/// Nothing is sent anywhere; the result is a salted SHA-256 so the stored file reveals no SSIDs.
/// Reading those values is the platform's job (<see cref="IHostPlatform.GetPrimaryNetwork"/>).
/// </summary>
public static class NetworkFingerprint
{
    public static NetworkIdentity? GetCurrent(byte[] salt)
    {
        var n = HostPlatform.Current.GetPrimaryNetwork();
        return n == null ? null : FromSnapshot(salt, n);
    }

    /// <summary>
    /// The hashed text is "kind|ssid|gateway|mac". It must stay exactly like this: saved network memory is keyed
    /// by it, and a different text would make every known network look new.
    /// </summary>
    internal static NetworkIdentity FromSnapshot(byte[] salt, NetworkSnapshot n)
    {
        var partial = $"{n.Kind}|{n.Ssid}|{n.Gateway}";
        var label = n.Ssid ?? $"{n.InterfaceName} ({n.Gateway})";
        var complete = n.GatewayMac.Length > 0 && (n.Ssid != null || !n.IsWireless);
        return new NetworkIdentity(Compute(salt, $"{partial}|{n.GatewayMac}"), label, Compute(salt, partial), complete);
    }

    /// <summary>
    /// A missing gateway MAC must not make a known network look new (that would start a full test). An incomplete
    /// identity is matched without the MAC to the current network, or else to the most recently tested one.
    /// </summary>
    public static NetworkIdentity Stabilize(NetworkIdentity id, NetworkIdentity? current, NetworkMemoryFile memory)
    {
        if (id.Complete || id.Partial.Length == 0) return id;
        if (current?.Partial == id.Partial) return current;
        var known = memory.Networks.Where(n => n.Value.Partial == id.Partial)
            .OrderByDescending(n => n.Value.TestedUtc).Select(n => n.Key).FirstOrDefault();
        return known != null ? id with { Hash = known } : id;
    }

    internal static string Compute(byte[] salt, string raw)
    {
        var data = new byte[salt.Length + Encoding.UTF8.GetByteCount(raw)];
        salt.CopyTo(data, 0);
        Encoding.UTF8.GetBytes(raw, 0, raw.Length, data, salt.Length);
        return Convert.ToHexString(SHA256.HashData(data));
    }

    /// <summary>Loads or creates the per-machine 32-byte salt.</summary>
    public static byte[] LoadOrCreateSalt(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var b = File.ReadAllBytes(path);
                if (b.Length == 32) return b;
            }
        }
        catch (IOException) { }
        var salt = RandomNumberGenerator.GetBytes(32);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, salt);
        return salt;
    }
}
