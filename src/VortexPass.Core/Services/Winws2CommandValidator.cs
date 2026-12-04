using System.Text.RegularExpressions;
using VortexPass.Core.Models;

namespace VortexPass.Core.Services;

/// <summary>
/// Strict validator for winws2 (zapret2) command lines before process launch.
/// Rejects legacy v1 flags, TCP parameters inside UDP sections, DNS port 53
/// capture, unknown Lua functions, and missing .lua / blob / list files.
/// </summary>
public static class Winws2CommandValidator
{
    public static readonly IReadOnlySet<string> BuiltInBlobs = new HashSet<string>(StringComparer.Ordinal)
    {
        "fake_default_tls",
        "fake_default_http",
        "fake_default_quic"
    };

    public static readonly IReadOnlyDictionary<string, string> KnownBlobsLuaFiles = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["fake_tls_google"] = Path.Combine("files", "tls_clienthello_www_google_com.bin"),
        ["fake_tls_max"] = Path.Combine("files", "tls_clienthello_max_ru.bin"),
        ["fake_tls_4pda"] = Path.Combine("files", "tls_clienthello_4pda_to.bin"),
        ["fake_quic_google"] = Path.Combine("files", "quic_initial_www_google_com.bin"),
        ["fake_discord_udp"] = Path.Combine("files", "ACTIVE_DISCORD_UDP.bin"),
        ["fake_game_udp"] = Path.Combine("files", "ACTIVE_GAME_UDP.bin"),
        ["fake_stun"] = Path.Combine("files", "stun.bin"),
        ["fake_wireguard"] = Path.Combine("files", "wireguard_initiation.bin")
    };

    public static readonly IReadOnlySet<string> AllowedLuaFunctions = new HashSet<string>(StringComparer.Ordinal)
    {
        "pass", "drop", "send", "pktmod",
        "http_domcase", "http_hostcase", "http_methodeol", "http_unixeol",
        "synack_split", "synack", "wsize", "wssize", "tls_client_hello_clone",
        "syndata", "rst", "fake", "multisplit", "multidisorder", "multidisorder_legacy",
        "hostfakesplit", "fakedsplit", "fakeddisorder", "tcpseg", "oob",
        "udplen", "dht_dn",
        "circular", "condition", "per_instance_condition", "stopif", "repeater",
        "wgobfs", "ippxor", "udp2icmp", "synhide", "luaexec"
    };

    private static readonly IReadOnlySet<string> TcpOnlyLuaFunctions = new HashSet<string>(StringComparer.Ordinal)
    {
        "http_domcase", "http_hostcase", "http_methodeol", "http_unixeol",
        "synack_split", "synack", "wsize", "wssize", "tls_client_hello_clone",
        "syndata", "rst", "multisplit", "multidisorder", "multidisorder_legacy",
        "hostfakesplit", "fakedsplit", "fakeddisorder", "tcpseg", "oob", "synhide"
    };

    private static readonly IReadOnlySet<string> UdpOnlyLuaFunctions = new HashSet<string>(StringComparer.Ordinal)
    {
        "udplen", "dht_dn", "wgobfs", "udp2icmp"
    };

    private static readonly IReadOnlySet<string> TcpOnlyActionArgs = new HashSet<string>(StringComparer.Ordinal)
    {
        "tcp_seq", "tcp_ack", "tcp_ts", "tcp_ts_up", "tcp_md5", "tcp_nop_del",
        "tcp_flags_set", "tcp_flags_unset", "tls_mod", "seqovl", "seqovl_pattern",
        "midhost", "host", "disorder_after", "wsize", "scale", "forced_cutoff",
        "urp", "char", "byte", "spell"
    };

    private static readonly IReadOnlySet<string> TcpOnlyPayloads = new HashSet<string>(StringComparer.Ordinal)
    {
        "http_req", "http_reply", "tls_client_hello", "tls_server_hello",
        "mtproto_initial", "xmpp_stream", "xmpp_starttls", "xmpp_proceed", "xmpp_features"
    };

    private static readonly IReadOnlySet<string> UdpOnlyPayloads = new HashSet<string>(StringComparer.Ordinal)
    {
        "quic_initial", "wireguard_initiation", "wireguard_response", "wireguard_cookie",
        "wireguard_keepalive", "wireguard_data", "dht", "discord_ip_discovery",
        "stun", "dtls_client_hello", "dtls_server_hello", "utp_bt_handshake"
    };

    private static readonly IReadOnlySet<string> TcpOnlyL7 = new HashSet<string>(StringComparer.Ordinal)
    {
        "http", "tls", "mtproto", "xmpp"
    };

    private static readonly IReadOnlySet<string> UdpOnlyL7 = new HashSet<string>(StringComparer.Ordinal)
    {
        "quic", "wireguard", "discord", "dtls", "dns", "utp_bt"
    };

    private static readonly Regex LegacyV1FlagRegex = new(
        @"(?<!\S)--(?:wf-tcp|wf-udp|dpi-desync(?:-[a-z0-9-]+)?|ip-id)(?:=|\s|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static void ValidateOrThrow(string command, string? binDirectory = null, bool checkFilesExist = true)
    {
        var result = Validate(command, binDirectory, checkFilesExist);
        if (!result.IsValid)
            throw new ArgumentException(result.Error ?? "Команда winws2 не прошла валидацию.");
    }

    public static Winws2ValidationResult Validate(string command, string? binDirectory = null, bool checkFilesExist = true)
    {
        if (string.IsNullOrWhiteSpace(command))
            return Winws2ValidationResult.Fail("Команда winws2 пуста.");

        if (command.Length > 32000)
            return Winws2ValidationResult.Fail("Команда winws2 превышает допустимую длину.");

        if (LegacyV1FlagRegex.IsMatch(command))
            return Winws2ValidationResult.Fail("Обнаружены устаревшие флаги winws v1 (--wf-tcp, --wf-udp, --dpi-desync* или --ip-id).");

        IReadOnlyList<string> tokens;
        try
        {
            tokens = Tokenize(command);
        }
        catch (ArgumentException ex)
        {
            return Winws2ValidationResult.Fail(ex.Message);
        }

        if (tokens.Count == 0)
            return Winws2ValidationResult.Fail("Команда winws2 не содержит аргументов.");

        var luaFiles = new List<string>();
        var dataFiles = new List<string>();
        var declaredBlobs = new HashSet<string>(BuiltInBlobs, StringComparer.Ordinal);
        var referencedBlobs = new HashSet<string>(StringComparer.Ordinal);
        var hasCapture = false;
        var hasLuaInit = false;

        // Split tokens into global prefix (up to first filter/action or --new) and per-profile sections.
        var sections = SplitSections(tokens);
        var activePayload = "known";
        var inSection = false;
        var sectionIsTcp = false;
        var sectionIsUdp = false;
        var sectionHasAction = false;
        var sectionHasTokensAfterNew = false;

        void FinalizeSection()
        {
            activePayload = "known";
            sectionIsTcp = false;
            sectionIsUdp = false;
            sectionHasAction = false;
            sectionHasTokensAfterNew = false;
        }

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token == "--new" || token.StartsWith("--new=", StringComparison.Ordinal))
            {
                if (inSection && (!sectionHasTokensAfterNew || (!sectionHasAction && (sectionIsTcp || sectionIsUdp))))
                    return Winws2ValidationResult.Fail("Обнаружена пустая секция --new или секция без --lua-desync.");
                FinalizeSection();
                inSection = true;
                continue;
            }

            if (inSection)
                sectionHasTokensAfterNew = true;

            if (token.StartsWith("--wf-tcp-out=", StringComparison.Ordinal) ||
                token.StartsWith("--wf-tcp-in=", StringComparison.Ordinal))
            {
                hasCapture = true;
                var value = token[(token.IndexOf('=') + 1)..];
                if (!IsValidPortFilter(value, forbidPort53: false))
                    return Winws2ValidationResult.Fail($"Некорректный TCP-фильтр захвата: {token}");
                continue;
            }

            if (token.StartsWith("--wf-udp-out=", StringComparison.Ordinal) ||
                token.StartsWith("--wf-udp-in=", StringComparison.Ordinal))
            {
                hasCapture = true;
                var value = token[(token.IndexOf('=') + 1)..];
                if (!IsValidPortFilter(value, forbidPort53: true))
                    return Winws2ValidationResult.Fail($"UDP-фильтр захвата запрещён для порта 53 (DNSGuard) или имеет неверный формат: {token}");
                continue;
            }

            if (token.StartsWith("--wf-raw=", StringComparison.Ordinal))
            {
                hasCapture = true;
                var raw = token["--wf-raw=".Length..];
                if (raw.Contains("udp", StringComparison.OrdinalIgnoreCase) &&
                    (!raw.Contains("udp.SrcPort != 53", StringComparison.OrdinalIgnoreCase) ||
                     !raw.Contains("udp.DstPort != 53", StringComparison.OrdinalIgnoreCase)))
                    return Winws2ValidationResult.Fail("Сырой UDP-фильтр --wf-raw обязан жёстко исключать порт 53 (udp.SrcPort != 53 and udp.DstPort != 53).");
                if (Regex.IsMatch(raw, @"\budp\.(?:Src|Dst)Port\s*==\s*53\b", RegexOptions.IgnoreCase))
                    return Winws2ValidationResult.Fail("Сырой UDP-фильтр --wf-raw не может захватывать порт 53.");
                continue;
            }

            if (token.StartsWith("--lua-init=", StringComparison.Ordinal))
            {
                hasLuaInit = true;
                var arg = token["--lua-init=".Length..];
                if (arg.StartsWith('@'))
                {
                    var file = arg[1..];
                    if (string.IsNullOrWhiteSpace(file))
                        return Winws2ValidationResult.Fail("Пустой путь в --lua-init.");
                    luaFiles.Add(file);
                    if (file.EndsWith("blobs.lua", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var kv in KnownBlobsLuaFiles)
                        {
                            declaredBlobs.Add(kv.Key);
                            dataFiles.Add(kv.Value);
                        }
                    }
                }
                continue;
            }

            if (token.StartsWith("--blob=", StringComparison.Ordinal))
            {
                var spec = token["--blob=".Length..];
                var colon = spec.IndexOf(':');
                if (colon <= 0 || colon == spec.Length - 1)
                    return Winws2ValidationResult.Fail($"Некорректный формат --blob: {token}");
                var name = spec[..colon];
                var source = spec[(colon + 1)..];
                if (source.StartsWith('+'))
                {
                    var at = source.IndexOf('@');
                    if (at <= 1) return Winws2ValidationResult.Fail($"Некорректное смещение в --blob: {token}");
                    source = source[at..];
                }
                if (source.StartsWith('@'))
                    dataFiles.Add(source[1..]);
                else if (!IsValidHexBlob(source))
                    return Winws2ValidationResult.Fail($"Некорректный hex-пейлоад в --blob: {token}");
                declaredBlobs.Add(name);
                continue;
            }

            if (token.StartsWith("--filter-tcp=", StringComparison.Ordinal))
            {
                inSection = true;
                sectionIsTcp = true;
                if (sectionIsUdp)
                    return Winws2ValidationResult.Fail("Одна секция winws2 не должна смешивать --filter-tcp и --filter-udp.");
                var value = token["--filter-tcp=".Length..];
                if (!IsValidPortFilter(value, forbidPort53: false))
                    return Winws2ValidationResult.Fail($"Некорректный фильтр --filter-tcp: {token}");
                continue;
            }

            if (token.StartsWith("--filter-udp=", StringComparison.Ordinal))
            {
                inSection = true;
                sectionIsUdp = true;
                if (sectionIsTcp)
                    return Winws2ValidationResult.Fail("Одна секция winws2 не должна смешивать --filter-tcp и --filter-udp.");
                var value = token["--filter-udp=".Length..];
                if (!IsValidPortFilter(value, forbidPort53: true))
                    return Winws2ValidationResult.Fail($"Фильтр --filter-udp запрещён для порта 53 (DNSGuard) или имеет неверный формат: {token}");
                continue;
            }

            if (token.StartsWith("--filter-l7=", StringComparison.Ordinal))
            {
                var protocols = token["--filter-l7=".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (protocols.Length == 0)
                    return Winws2ValidationResult.Fail("Пустой список протоколов в --filter-l7.");
                foreach (var proto in protocols)
                {
                    if (proto == "dns")
                        return Winws2ValidationResult.Fail("Протокол dns запрещён в фильтрах winws2 (конфликт с DNSGuard).");
                    if (sectionIsUdp && TcpOnlyL7.Contains(proto))
                        return Winws2ValidationResult.Fail($"TCP-протокол --filter-l7={proto} недопустим внутри UDP-секции.");
                    if (sectionIsTcp && UdpOnlyL7.Contains(proto))
                        return Winws2ValidationResult.Fail($"UDP-протокол --filter-l7={proto} недопустим внутри TCP-секции.");
                }
                continue;
            }

            if (token.StartsWith("--hostlist=", StringComparison.Ordinal) ||
                token.StartsWith("--hostlist-exclude=", StringComparison.Ordinal) ||
                token.StartsWith("--ipset=", StringComparison.Ordinal) ||
                token.StartsWith("--ipset-exclude=", StringComparison.Ordinal))
            {
                var path = token[(token.IndexOf('=') + 1)..];
                if (string.IsNullOrWhiteSpace(path))
                    return Winws2ValidationResult.Fail($"Пустой путь файла списка: {token}");
                dataFiles.Add(path);
                continue;
            }

            if (token.StartsWith("--payload=", StringComparison.Ordinal))
            {
                var payloads = token["--payload=".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (payloads.Length == 0)
                    return Winws2ValidationResult.Fail("Пустой параметр --payload.");
                foreach (var rawP in payloads)
                {
                    var p = rawP.TrimStart('~');
                    if (p is "dns_query" or "dns_response")
                        return Winws2ValidationResult.Fail("Payload DNS запрещён в winws2 (конфликт с DNSGuard).");
                    if (sectionIsUdp && TcpOnlyPayloads.Contains(p))
                        return Winws2ValidationResult.Fail($"TCP payload '{p}' недопустим в UDP-секции.");
                    if (sectionIsTcp && UdpOnlyPayloads.Contains(p))
                        return Winws2ValidationResult.Fail($"UDP payload '{p}' недопустим в TCP-секции.");
                }
                activePayload = token["--payload=".Length..];
                continue;
            }

            if (token.StartsWith("--out-range=", StringComparison.Ordinal) ||
                token.StartsWith("--in-range=", StringComparison.Ordinal))
            {
                var range = token[(token.IndexOf('=') + 1)..];
                if (string.IsNullOrEmpty(range) ||
                    !Regex.IsMatch(range, @"^(?:(?:[nadsp]\d+|[ax])(?:[-<](?:[nadsp]\d+|[ax])?)?|[-<](?:[nadsp]\d+|[ax]))$", RegexOptions.CultureInvariant))
                    return Winws2ValidationResult.Fail($"Некорректный диапазон пакетов: {token}");
                continue;
            }

            if (token.StartsWith("--lua-desync=", StringComparison.Ordinal))
            {
                sectionHasAction = true;
                var spec = token["--lua-desync=".Length..];
                var parts = spec.Split(':');
                var func = parts[0];
                if (string.IsNullOrWhiteSpace(func) || !AllowedLuaFunctions.Contains(func))
                    return Winws2ValidationResult.Fail($"Неизвестная или запрещённая Lua-функция '{func}' в --lua-desync.");

                if (sectionIsUdp && TcpOnlyLuaFunctions.Contains(func))
                    return Winws2ValidationResult.Fail($"TCP-функция '{func}' недопустима внутри UDP-секции.");
                if (sectionIsTcp && UdpOnlyLuaFunctions.Contains(func))
                    return Winws2ValidationResult.Fail($"UDP-функция '{func}' недопустима внутри TCP-секции.");
                var activePayloadParts = activePayload.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (func == "syndata" && !activePayloadParts.Contains("empty", StringComparer.Ordinal) && activePayload != "known" && activePayload != "all")
                    return Winws2ValidationResult.Fail("Функция syndata требует --payload=empty (SYN-пакет не имеет L7-пейлоада).");

                var argCheck = ValidateLuaDesyncArgs(func, parts.Skip(1), sectionIsUdp, referencedBlobs);
                if (argCheck is not null)
                    return Winws2ValidationResult.Fail(argCheck);
                continue;
            }

            if (token.StartsWith("--hostlist-domains=", StringComparison.Ordinal) ||
                token.StartsWith("--hostlist-exclude-domains=", StringComparison.Ordinal) ||
                token.StartsWith("--ipset-ip=", StringComparison.Ordinal) ||
                token.StartsWith("--ipset-exclude-ip=", StringComparison.Ordinal) ||
                token.StartsWith("--wf-l3=", StringComparison.Ordinal) ||
                token == "--wf-dup-check" ||
                token.StartsWith("--wf-dup-check=", StringComparison.Ordinal) ||
                token.StartsWith("--wf-tcp-empty=", StringComparison.Ordinal) ||
                token.StartsWith("--wf-filter-lan=", StringComparison.Ordinal) ||
                token.StartsWith("--wf-filter-loopback=", StringComparison.Ordinal) ||
                token.StartsWith("--filter-l3=", StringComparison.Ordinal) ||
                token.StartsWith("--dry-run", StringComparison.Ordinal) ||
                token.StartsWith("--comment=", StringComparison.Ordinal) ||
                token.StartsWith("--name=", StringComparison.Ordinal))
            {
                continue;
            }

            return Winws2ValidationResult.Fail($"Неподдерживаемый или неизвестный параметр winws2: {token}");
        }

        if (!hasCapture)
            return Winws2ValidationResult.Fail("В команде winws2 отсутствуют фильтры захвата (--wf-tcp-out / --wf-udp-out / --wf-raw).");
        if (!hasLuaInit)
            return Winws2ValidationResult.Fail("В команде winws2 отсутствует инициализация библиотек --lua-init.");
        if (!luaFiles.Any(f => f.EndsWith("zapret-lib.lua", StringComparison.OrdinalIgnoreCase)) ||
            !luaFiles.Any(f => f.EndsWith("zapret-antidpi.lua", StringComparison.OrdinalIgnoreCase)))
            return Winws2ValidationResult.Fail("Команда winws2 должна подключать zapret-lib.lua и zapret-antidpi.lua.");
        if (sections == 0 || (inSection && !sectionHasTokensAfterNew) || (!sectionHasAction && (sectionIsTcp || sectionIsUdp)))
            return Winws2ValidationResult.Fail("Команда winws2 не содержит действующих профилей фильтрации или оканчивается пустой секцией --new.");

        foreach (var blob in referencedBlobs)
        {
            if (IsValidHexBlob(blob)) continue;
            if (!declaredBlobs.Contains(blob))
                return Winws2ValidationResult.Fail($"Указан необъявленный blob '{blob}' (нет в blobs.lua, --blob или встроенных шаблонах).");
        }

        var allFiles = luaFiles.Concat(dataFiles).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (checkFilesExist && !string.IsNullOrWhiteSpace(binDirectory))
        {
            foreach (var file in allFiles)
            {
                var resolved = Path.IsPathRooted(file) ? file : Path.Combine(binDirectory, file);
                if (!File.Exists(resolved))
                    return Winws2ValidationResult.Fail($"Не найден обязательный файл для winws2: {file}");
            }
        }

        return Winws2ValidationResult.Ok(allFiles, referencedBlobs.Order(StringComparer.Ordinal).ToArray());
    }

    private static string? ValidateLuaDesyncArgs(string func, IEnumerable<string> args, bool sectionIsUdp, HashSet<string> referencedBlobs)
    {
        var hasPos = false;
        var hasBlob = false;
        foreach (var rawArg in args)
        {
            if (string.IsNullOrWhiteSpace(rawArg))
                return $"Пустой аргумент в --lua-desync={func}.";

            var eq = rawArg.IndexOf('=');
            var key = eq >= 0 ? rawArg[..eq] : rawArg;
            var val = eq >= 0 ? rawArg[(eq + 1)..] : null;

            if (sectionIsUdp && TcpOnlyActionArgs.Contains(key))
                return $"TCP-модификатор '{key}' недопустим внутри UDP-секции ({func}).";

            switch (key)
            {
                case "blob":
                case "pattern":
                case "seqovl_pattern":
                    if (string.IsNullOrWhiteSpace(val))
                        return $"Аргумент '{key}' в {func} требует имя blob или 0xHEX.";
                    if (key == "blob") hasBlob = true;
                    referencedBlobs.Add(val);
                    break;
                case "tcp_seq":
                case "tcp_ack":
                case "tcp_ts":
                    if (!int.TryParse(val, out _))
                        return $"Модификатор '{key}' в {func} требует целочисленное смещение (например, {key}=-1000).";
                    break;
                case "ip_ttl":
                case "ip6_ttl":
                    if (!int.TryParse(val, out var ttl) || ttl is < 1 or > 255)
                        return $"Некорректный TTL '{val}' в {func}.";
                    break;
                case "ip_autottl":
                case "ip6_autottl":
                    if (string.IsNullOrWhiteSpace(val) || !Regex.IsMatch(val, @"^[-+]?\d+,\d+-\d+$", RegexOptions.CultureInvariant))
                        return $"Некорректный формат {key}='{val}' (ожидается delta,min-max, например -2,3-20).";
                    break;
                case "repeats":
                    if (!int.TryParse(val, out var repeats) || repeats is < 1 or > 20)
                        return $"Некорректное число повторов repeats='{val}' в {func}.";
                    break;
                case "seqovl":
                    if (func == "multisplit" || func == "fakedsplit" || func == "tcpseg")
                    {
                        if (!int.TryParse(val, out var ovl) || ovl < 0 || ovl > 2048)
                            return $"Некорректный seqovl='{val}' в {func}.";
                    }
                    else if (string.IsNullOrWhiteSpace(val))
                    {
                        return $"Пустой seqovl в {func}.";
                    }
                    break;
                case "pos":
                    if (string.IsNullOrWhiteSpace(val))
                        return $"Пустой параметр pos в {func}.";
                    if (func is "fakedsplit" or "fakeddisorder" && val.Contains(','))
                        return $"Функция {func} принимает только одну позицию pos (не список '{val}').";
                    hasPos = true;
                    break;
                case "tls_mod":
                    if (string.IsNullOrWhiteSpace(val))
                        return $"Пустой параметр tls_mod в {func}.";
                    foreach (var mod in val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (mod is not ("rnd" or "rndsni" or "dupsid" or "padencap") && !mod.StartsWith("sni=", StringComparison.Ordinal))
                            return $"Неизвестный модификатор tls_mod='{mod}' в {func}.";
                    }
                    break;
                case "ip_id":
                    if (val is not ("seq" or "rnd" or "zero" or "none"))
                        return $"Неизвестный режим ip_id='{val}' в {func}.";
                    break;
                case "ipfrag":
                    break;
                case "ipfrag_pos_udp":
                case "ipfrag_pos_tcp":
                    if (!int.TryParse(val, out var fragPos) || fragPos < 8 || fragPos % 8 != 0 || fragPos > 1400)
                        return $"Позиция фрагментации {key}='{val}' должна быть кратна 8.";
                    break;
            }
        }

        if (func == "fake" && !hasBlob)
            return "Функция fake в winws2 обязательно требует аргумент blob=<имя|0xHEX>.";
        if (func == "tcpseg" && !hasPos)
            return "Функция tcpseg в winws2 обязательно требует аргумент pos=...";
        return null;
    }

    private static int SplitSections(IReadOnlyList<string> tokens) =>
        1 + tokens.Count(t => t == "--new" || t.StartsWith("--new=", StringComparison.Ordinal));

    private static bool IsValidHexBlob(string value) =>
        value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
        value.Length > 2 &&
        value.Length % 2 == 0 &&
        value[2..].All(Uri.IsHexDigit);

    public static bool IsValidPortFilter(string value, bool forbidPort53)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (value == "*") return !forbidPort53;
        foreach (var rawPart in value.Split(',', StringSplitOptions.TrimEntries))
        {
            if (string.IsNullOrWhiteSpace(rawPart)) return false;
            var part = rawPart.StartsWith('~') ? rawPart[1..] : rawPart;
            var negated = rawPart.StartsWith('~');
            var dash = part.IndexOf('-');
            if (dash < 0)
            {
                if (!int.TryParse(part, out var port) || port < 1 || port > 65535) return false;
                if (forbidPort53 && !negated && port == 53) return false;
            }
            else
            {
                if (!int.TryParse(part[..dash], out var start) || !int.TryParse(part[(dash + 1)..], out var end))
                    return false;
                if (start < 1 || end > 65535 || start > end) return false;
                if (forbidPort53 && !negated && start <= 53 && end >= 53) return false;
            }
        }
        return true;
    }

    public static IReadOnlyList<string> Tokenize(string command)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        var hasToken = false;

        for (var i = 0; i < command.Length; i++)
        {
            var ch = command[i];
            if (inQuotes)
            {
                if (ch == '\\' && i + 1 < command.Length && command[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else if (ch == '"')
                {
                    inQuotes = false;
                }
                else
                {
                    current.Append(ch);
                }
            }
            else
            {
                if (char.IsWhiteSpace(ch))
                {
                    if (hasToken)
                    {
                        tokens.Add(current.ToString());
                        current.Clear();
                        hasToken = false;
                    }
                }
                else if (ch == '"')
                {
                    inQuotes = true;
                    hasToken = true;
                }
                else
                {
                    current.Append(ch);
                    hasToken = true;
                }
            }
        }

        if (inQuotes)
            throw new ArgumentException("Незакрытая кавычка в аргументах winws2.");
        if (hasToken)
            tokens.Add(current.ToString());
        return tokens;
    }
}
