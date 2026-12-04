using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using VortexPass.Core.Models;

namespace VortexPass.Core.Services;

public sealed record WarpEndpoint(string Protocol, string Address, int Port)
{
    public string Authority => new IPEndPoint(IPAddress.Parse(Address), Port).ToString();
}

public sealed record WarpUdpStrategy(int Repeats, string Cutoff, string Ttl, bool AnyProtocol)
{
    public string Key => FormattableString.Invariant($"{Repeats}-{Cutoff}-{Ttl}-{(AnyProtocol ? 1 : 0)}");
}

public static class WarpUdpCatalog
{
    private static readonly string[] Cutoffs = ["n2", "n3", "d2"];
    private static readonly string[] Ttls = ["default", "ttl3", "ttl5", "auto"];
    private static readonly int[] MasquePorts = [443, 500, 1701, 4500, 4443, 8443, 8095];
    private static readonly int[] WireGuardPorts = [2408, 500, 1701, 4500];
    private static readonly string[] MasqueIngress = ["162.159.197.0/24", "162.159.198.0/24", "2606:4700:102::/48", "2606:4700:103::2/128"];
    private static readonly string[] WireGuardIngress = ["162.159.192.0/24", "162.159.193.0/24", "188.114.96.0/22", "2606:4700:100::/48"];

    // Curated pairs from WARP ingress and previously observed client endpoints.
    // The explicit tunnel connection validates each pair on the current network.
    public static IReadOnlyList<WarpEndpoint> Endpoints { get; } = Array.AsReadOnly<WarpEndpoint>(
    [
        new("masque", "162.159.198.2", 443), new("masque", "162.159.198.2", 8443),
        new("masque", "162.159.197.1", 443), new("masque", "2606:4700:103::2", 4443),
        new("wireguard", "162.159.192.1", 2408), new("wireguard", "162.159.193.1", 2408),
        new("wireguard", "188.114.97.1", 500)
    ]);

    public static string Encode(string protocol, WarpEndpoint? endpoint, WarpUdpStrategy strategy)
    {
        if (protocol is not ("masque" or "wireguard") || endpoint is not null &&
            (endpoint.Protocol != protocol || !Endpoints.Contains(endpoint)) || !IsValid(strategy, endpoint))
            throw new ArgumentException("Недопустимая UDP-стратегия WARP.");
        return "warp-udp-v1/" + protocol + "/" + (endpoint?.Authority ?? "auto") + "/" + strategy.Key;
    }

    public static bool IsValid(WarpUdpStrategy strategy, WarpEndpoint? endpoint) =>
        strategy.Repeats is >= 2 and <= 11 && Cutoffs.Contains(strategy.Cutoff) && Ttls.Contains(strategy.Ttl) &&
        (!strategy.AnyProtocol || endpoint is not null);

    public static bool IsCatalogMode(string mode) => mode.StartsWith("warp-udp-v1/", StringComparison.Ordinal);

    public static string Compose(string mode) => Compose(mode, EngineKind.WinwsV2);

    public static string Compose(string mode, EngineKind engine) =>
        engine == EngineKind.WinwsV1 ? ComposeV1(mode) : ComposeV2(mode);

    public static string ComposeV2(string mode)
    {
        var (protocol, _, strategy, ingress, ports, raw) = ParseModeAndRawFilter(mode);
        var masque = protocol == "masque";
        var l7 = masque ? "quic" : "wireguard";
        var payload = masque ? "quic_initial" : "wireguard_initiation";
        var blob = masque ? "fake_quic_google" : "fake_wireguard";
        var anySuffix = strategy.AnyProtocol ? ",unknown" : string.Empty;
        var ttl = strategy.Ttl switch
        {
            "ttl3" => ":ip_ttl=3",
            "ttl5" => ":ip_ttl=5",
            "auto" => ":ip_autottl=-1,3-12",
            _ => string.Empty
        };

        var luaInits = string.Join(' ',
            Winws2ProfileComposer.FormatLuaInitArg(Path.Combine("lua", "zapret-lib.lua")),
            Winws2ProfileComposer.FormatLuaInitArg(Path.Combine("lua", "zapret-antidpi.lua")),
            Winws2ProfileComposer.FormatLuaInitArg(Path.Combine("lua", "blobs.lua")));

        var command = FormattableString.Invariant(
            $"--wf-raw=\"{raw}\" {luaInits} --filter-udp={string.Join(",", ports)} --ipset-ip={string.Join(",", ingress)} --filter-l7={l7}{anySuffix} --payload={payload}{anySuffix} --out-range=-{strategy.Cutoff} --lua-desync=fake:blob={blob}:repeats={strategy.Repeats}{ttl}");
        Winws2CommandValidator.ValidateOrThrow(command, binDirectory: null, checkFilesExist: false);
        return command;
    }

    public static string ComposeV1(string mode)
    {
        var (protocol, _, strategy, ingress, ports, raw) = ParseModeAndRawFilter(mode);
        var masque = protocol == "masque";
        var l7 = masque ? "quic" : "wireguard";
        // With no explicit fake-wireguard override, the pinned engine supplies
        // its built-in WireGuard initiation payload. QUIC has a pinned asset.
        var fake = masque ? " --dpi-desync-fake-quic=files\\quic_initial_www_google_com.bin" : "";
        var extra = strategy.AnyProtocol ? " --dpi-desync-any-protocol=1" : "";
        var ttl = strategy.Ttl switch
        {
            "ttl3" => " --dpi-desync-ttl=3",
            "ttl5" => " --dpi-desync-ttl=5",
            "auto" => " --dpi-desync-autottl=-1:3-12",
            _ => ""
        };
        return FormattableString.Invariant($"--wf-raw=\"{raw}\" --filter-udp={string.Join(",", ports)} --ipset-ip={string.Join(",", ingress)} --filter-l7={l7}{(strategy.AnyProtocol ? ",unknown" : "")} --dpi-desync=fake{fake}{extra}{ttl} --dpi-desync-repeats={strategy.Repeats} --dpi-desync-cutoff={strategy.Cutoff} --new");
    }

    private static (string Protocol, WarpEndpoint? Endpoint, WarpUdpStrategy Strategy, string[] Ingress, int[] Ports, string RawFilter) ParseModeAndRawFilter(string mode)
    {
        var parts = mode.Split('/');
        if (parts.Length != 4 || parts[0] != "warp-udp-v1")
            throw new ArgumentException("Неизвестный формат UDP-стратегии WARP.");
        var endpoint = Endpoints.FirstOrDefault(e => e.Protocol == parts[1] && e.Authority == parts[2]);
        var options = parts[3].Split('-');
        if (options.Length != 4 || !int.TryParse(options[0], NumberStyles.None, CultureInfo.InvariantCulture, out var repeats) ||
            options[3] is not ("0" or "1") || endpoint is null && parts[2] != "auto")
            throw new ArgumentException("Неверные параметры UDP-стратегии WARP.");
        var strategy = new WarpUdpStrategy(repeats, options[1], options[2], options[3] == "1");
        if (Encode(parts[1], endpoint, strategy) != mode) throw new ArgumentException("Неканоническая UDP-стратегия WARP.");

        var masque = parts[1] == "masque";
        string[] ingress = endpoint is null ? (masque ? MasqueIngress : WireGuardIngress) : [endpoint.Address];
        int[] ports = endpoint is null ? (masque ? MasquePorts : WireGuardPorts) : [endpoint.Port];
        string Direction(string direction, string side)
        {
            var address = string.Join(" or ", ingress.Select(ip => AddressFilter(ip, side)));
            var port = string.Join(" or ", ports.Select(p => $"udp.{side}Port == {p}"));
            return $"({direction} and ({address}) and ({port}))";
        }
        var raw = $"udp and !loopback and !impostor and udp.SrcPort != 53 and udp.DstPort != 53 and ({Direction("outbound", "Dst")} or {Direction("inbound", "Src")})";
        return (parts[1], endpoint, strategy, ingress, ports, raw);
    }

    private static string AddressFilter(string value, string side)
    {
        var pieces = value.Split('/');
        var first = IPAddress.Parse(pieces[0]);
        var field = first.AddressFamily == AddressFamily.InterNetwork ? $"ip.{side}Addr" : $"ipv6.{side}Addr";
        if (pieces.Length == 1) return $"{field} == {first}";
        var bits = int.Parse(pieces[1], CultureInfo.InvariantCulture);
        var end = first.GetAddressBytes();
        for (var bit = bits; bit < end.Length * 8; bit++) end[bit / 8] |= (byte)(1 << (7 - bit % 8));
        return $"({field} >= {first} and {field} <= {new IPAddress(end)})";
    }

    public static string ModelSchema(int routeCount)
    {
        static object Integers(IEnumerable<int> values) => new { type = "integer", @enum = values.ToArray() };
        return JsonSerializer.Serialize(new
        {
            type = "array", minItems = 5, maxItems = 5,
            prefixItems = new[]
            {
                Integers(Enumerable.Range(0, routeCount)),
                Integers(new[] { 0 }.Concat(Enumerable.Range(2, 10))),
                Integers(Enumerable.Range(0, 3)),
                Integers(Enumerable.Range(0, 4)),
                Integers(new[] { 0, 1 })
            }
        });
    }

    public static WarpUdpStrategy DecodeModelBlock(int repeats, int cutoff, int ttl, int any)
    {
        if (repeats is < 2 or > 11 || cutoff < 0 || cutoff >= Cutoffs.Length ||
            ttl < 0 || ttl >= Ttls.Length || any is not (0 or 1))
            throw new JsonException("Параметры выхода модели вне UDP-каталога.");
        return new(repeats, Cutoffs[cutoff], Ttls[ttl], any == 1);
    }
}
