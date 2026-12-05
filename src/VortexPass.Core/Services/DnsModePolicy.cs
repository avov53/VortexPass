namespace VortexPass.Core.Services;

public static class DnsModePolicy
{
    public static string Normalize(string? mode) => mode switch
    {
        "system" => "system",
        "google-udp" => "google-udp",
        "doh" => "doh",
        _ => "auto"
    };
    public static bool IsLocal(string name, string? adapterSuffix = null)
    {
        name = name.TrimEnd('.').ToLowerInvariant();
        bool InZone(string zone) => name == zone || name.EndsWith("." + zone, StringComparison.OrdinalIgnoreCase);
        if (!name.Contains('.') || InZone("local") || InZone("lan") || InZone("home.arpa")) return true;
        if (InZone("10.in-addr.arpa") || InZone("168.192.in-addr.arpa") || InZone("127.in-addr.arpa") ||
            InZone("254.169.in-addr.arpa") || InZone("c.f.ip6.arpa") || InZone("d.f.ip6.arpa")) return true;
        if (Enumerable.Range(16, 16).Any(i => InZone(i + ".172.in-addr.arpa"))) return true;
        return !string.IsNullOrWhiteSpace(adapterSuffix) && !InZone("arpa") && InZone(adapterSuffix.Trim('.'));
    }
    public static bool IsSinkhole(System.Net.IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (System.Net.IPAddress.IsLoopback(address)) return true;
        if (bytes.Length == 16) return address.Equals(System.Net.IPAddress.IPv6Any) || address.IsIPv6LinkLocal || (bytes[0] & 0xfe) == 0xfc;
        return bytes[0] is 0 or 10 || bytes[0] == 169 && bytes[1] == 254 ||
            bytes[0] == 172 && bytes[1] is >=16 and <=31 || bytes[0] == 192 && bytes[1] == 168;
    }
    public static bool UsesGuard(string? mode) => Normalize(mode) != "system";
}
