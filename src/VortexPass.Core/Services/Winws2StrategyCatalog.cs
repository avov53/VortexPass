using System.Text.RegularExpressions;
using VortexPass.Core.Models;

namespace VortexPass.Core.Services;

public sealed record Winws2BlobDescriptor(string Id, string BlobName, string FilePath, string Sni, string Sha256);

public sealed record Winws2QuicCatalogEntry(
    string Id,
    string Mode,
    string Blob,
    int Repeats,
    string Cutoff,
    string Ttl,
    int IpFragPos = 8);

public sealed record Winws2CatalogEntry(
    string Id,
    string LabelText,
    Winws2AtomicParams Atomic,
    string QuicId)
{
    public string Family => Atomic.Desync;
    public string Split => Atomic.Pos;
    public int Repeats => Atomic.Repeats;
    public int QuicRepeats => Atomic.QuicRepeats;
    public string Blob => Atomic.Blob;
}

public static partial class Winws2StrategyCatalog
{
    public const int Version = 2;
    public const string EngineVersion = "winws2 v1.0.4";
    public const string EngineSha256 = "31702b09b424893be881116f3fe9257721d9795e8c570aa27c66a900fe384bfb";

    public static readonly Winws2BlobDescriptor[] Templates =
    [
        new("google", "fake_tls_google", Path.Combine("files", "tls_clienthello_www_google_com.bin"), "www.google.com", "936c2bee4cfb80aa3c426b2dcbcc834b3fbcd1adb17172959dc569c73a14275c"),
        new("max", "fake_tls_max", Path.Combine("files", "tls_clienthello_max_ru.bin"), "max.ru", "4ee0870abe0a0128600b0095189987ba1d210dae8bf963bc725aff49cf922624"),
        new("4pda", "fake_tls_4pda", Path.Combine("files", "tls_clienthello_4pda_to.bin"), "4pda.to", "eefeaf09dde8d69b1f176212541f63c68b314a33a335eced99a8a29f17254da8")
    ];

    public static readonly IReadOnlyList<Winws2QuicCatalogEntry> QuicBlocks =
    [
        new("quic-v2-fake-r2", "fake", "fake_quic_google", 2, "-d2", "none"),
        new("quic-v2-fake-r4", "fake", "fake_quic_google", 4, "-d2", "none"),
        new("quic-v2-fake-r6", "fake", "fake_quic_google", 6, "-d2", "none"),
        new("quic-v2-autottl-r2", "fake", "fake_quic_google", 2, "-d2", "ip_autottl=-2,3-20"),
        new("quic-v2-ipfrag8", "ipfrag", "fake_quic_google", 1, "-d2", "none", 8),
        new("quic-v2-fake-ipfrag8", "fake+ipfrag", "fake_quic_google", 2, "-d2", "none", 8)
    ];

    public static readonly IReadOnlyList<Winws2CatalogEntry> Entries = BuildEntries();

    private static Winws2CatalogEntry[] BuildEntries()
    {
        var list = new List<Winws2CatalogEntry>();

        void Add(string id, string label, Winws2AtomicParams atomic, string quicId = "quic-v2-fake-r2") =>
            list.Add(new Winws2CatalogEntry(id, label, atomic, quicId));

        // Clean segmentation (safe on light level and BAD_MAC recovery)
        Add("v2-multisplit-1_midsld-n3", "winws2 · multisplit 1,midsld",
            new("multisplit", "1,midsld", "fake_tls_google", "none", "none", "none", 0, "-n3", QuicRepeats: 1),
            "quic-v2-fake-r2");
        Add("v2-multisplit-midsld-n3", "winws2 · multisplit midsld",
            new("multisplit", "midsld", "fake_tls_google", "none", "none", "none", 0, "-n3", QuicRepeats: 2),
            "quic-v2-fake-r2");
        Add("v2-multisplit-seqovl-google", "winws2 · multisplit seqovl Google",
            new("multisplit", "1", "fake_tls_google", "none", "none", "none", 0, "-n3", SeqOvl: 681, SeqOvlPattern: "fake_tls_google", IpId: "zero", QuicRepeats: 2),
            "quic-v2-fake-r2");

        // Multidisorder
        Add("v2-multidisorder-1_midsld-n3", "winws2 · multidisorder 1,midsld",
            new("multidisorder", "1,midsld", "fake_tls_google", "none", "none", "none", 0, "-n3", QuicRepeats: 1),
            "quic-v2-fake-r2");
        Add("v2-multidisorder-midsld-n3", "winws2 · multidisorder midsld",
            new("multidisorder", "midsld", "fake_tls_google", "none", "none", "none", 0, "-n3", QuicRepeats: 2),
            "quic-v2-fake-r2");

        // Fake + multisplit / multidisorder across templates and foolings
        foreach (var tpl in Templates)
        {
            foreach (var (foolId, fooling, ttl) in new[]
            {
                ("ack_tsup", "tcp_ack=-66000:tcp_ts_up", "none"),
                ("ts", "tcp_ts=-1000", "none"),
                ("autottl", "none", "ip_autottl=-2,3-20"),
                ("md5", "tcp_md5", "none")
            })
            {
                foreach (var split in new[] { "1,midsld", "midsld" })
                foreach (var repeats in new[] { 2, 4 })
                foreach (var q in new[] { 1, 2 })
                {
                    var splitTag = split.Replace(',', '_');
                    Add($"v2-fake_multisplit-{splitTag}-{tpl.Id}-{foolId}-r{repeats}-q{q}",
                        $"winws2 · fake+multisplit ({tpl.Id}, {foolId})",
                        new("fake+multisplit", split, tpl.BlobName, $"rnd,dupsid,sni={tpl.Sni}", fooling, ttl, repeats, "-n3", QuicRepeats: q),
                        q == 1 ? "quic-v2-fake-r2" : "quic-v2-fake-r4");

                    Add($"v2-fake_disorder-{splitTag}-{tpl.Id}-{foolId}-r{repeats}-q{q}",
                        $"winws2 · fake+multidisorder ({tpl.Id}, {foolId})",
                        new("fake+multidisorder", split, tpl.BlobName, $"rnd,dupsid,sni={tpl.Sni}", fooling, ttl, repeats, "-n3", QuicRepeats: q),
                        q == 1 ? "quic-v2-fake-r2" : "quic-v2-fake-r4");
                }
            }
        }

        // Fakedsplit & fakeddisorder (single position marker)
        Add("v2-fakedsplit-1-ts-r2", "winws2 · fakedsplit (1, tcp_ts)",
            new("fakedsplit", "1", "fake_tls_google", "none", "tcp_ts=-1000", "none", 2, "-n3", QuicRepeats: 2),
            "quic-v2-fake-r2");
        Add("v2-fake_fakedsplit-midsld-ack-r4", "winws2 · fake+fakedsplit (midsld, tcp_ack)",
            new("fake+fakedsplit", "midsld", "fake_tls_google", "rnd,dupsid,sni=www.google.com", "tcp_ack=-66000:tcp_ts_up", "none", 4, "-n3", QuicRepeats: 2),
            "quic-v2-fake-r4");
        Add("v2-fakeddisorder-1-ts-r2", "winws2 · fakeddisorder (1, tcp_ts)",
            new("fakeddisorder", "1", "fake_tls_max", "none", "tcp_ts=-1000", "none", 2, "-n3", QuicRepeats: 2),
            "quic-v2-autottl-r2");

        // Hostfakesplit
        Add("v2-hostfakesplit-google-ts-r2", "winws2 · hostfakesplit (google, tcp_ts)",
            new("hostfakesplit", "midsld", "fake_tls_google", "sni=www.google.com", "tcp_ts=-1000", "none", 2, "-n3", IpId: "zero", QuicRepeats: 2),
            "quic-v2-fake-r2");

        // Syndata + fakeddisorder
        Add("v2-syndata-fakeddisorder-google-r2", "winws2 · syndata+fakeddisorder (google)",
            new("syndata+fakeddisorder", "1", "fake_tls_google", "rnd,dupsid,sni=www.google.com", "tcp_ts=-1000", "none", 2, "-n3", QuicRepeats: 2),
            "quic-v2-fake-r2");
        Add("v2-syndata-multisplit-max-r2", "winws2 · syndata+multisplit (max)",
            new("syndata+multisplit", "1,midsld", "fake_tls_max", "rnd,dupsid,sni=max.ru", "tcp_ts=-1000", "none", 2, "-n3", QuicRepeats: 2),
            "quic-v2-ipfrag8");

        return list.ToArray();
    }

    public static bool IsCatalogId(string? id) =>
        id?.StartsWith("v2-", StringComparison.Ordinal) == true ||
        id?.StartsWith("quic-v2-", StringComparison.Ordinal) == true;

    public static Winws2CatalogEntry? Find(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : Entries.FirstOrDefault(e => e.Id == id);

    public static Winws2QuicCatalogEntry? FindQuic(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : QuicBlocks.FirstOrDefault(q => q.Id == id);

    public static Winws2CatalogEntry Require(string id, string level)
    {
        var entry = Find(id);
        if (entry is null)
            throw new ArgumentException($"Неизвестный вариант каталога winws2: {id}");
        if (!IsAllowedForLevel(entry.Atomic, level))
            throw new ArgumentException($"Вариант '{id}' выходит за пределы уровня '{level}'.");
        return entry;
    }

    public static bool IsAllowedForLevel(Winws2AtomicParams atomic, string level)
    {
        level = WinwsProfileComposer.NormalizeLevel(level);
        if (atomic.Repeats > AdvisorStrategyPolicy.MaxTcpRepeats(level)) return false;
        if (atomic.SeqOvl > AdvisorStrategyPolicy.MaxOverlap(level)) return false;
        if (atomic.QuicRepeats is < 1 or > 6) return false;
        if (level == "light" && atomic.Desync is not ("multisplit" or "multidisorder" or "fake") && !atomic.Ttl.StartsWith("ip_autottl", StringComparison.Ordinal))
            return false;
        if (level == "light" && atomic.Desync.Contains("syndata", StringComparison.Ordinal))
            return false;
        return true;
    }

    public static IEnumerable<Winws2CatalogEntry> Allowed(string level) =>
        Entries.Where(e => IsAllowedForLevel(e.Atomic, level));

    public static IEnumerable<Winws2CatalogEntry> Ordered(string level, IReadOnlyList<ServiceRouteGroup>? evidence)
    {
        var integrity = evidence?.Any(g => g.Detail.Contains("BAD_MAC", StringComparison.OrdinalIgnoreCase)) == true;
        return Allowed(level)
            .OrderBy(e => integrity && (e.Atomic.Desync.Contains("fake", StringComparison.Ordinal) || e.Atomic.SeqOvl > 0) ? 1 : 0)
            .ThenBy(e => e.Atomic.Desync is "multisplit" or "multidisorder" ? 0 : 1)
            .ThenBy(e => e.Atomic.Pos == "1,midsld" ? 0 : e.Atomic.Pos == "midsld" ? 1 : 2)
            .ThenBy(e => e.Atomic.Repeats > 2 ? 1 : 0)
            .ThenBy(e => e.Atomic.Blob == "fake_tls_google" ? 0 : e.Atomic.Blob == "fake_tls_max" ? 1 : 2)
            .ThenBy(e => e.Atomic.QuicRepeats);
    }

    public static void ValidateAtomicParams(Winws2AtomicParams atomic, string level)
    {
        level = WinwsProfileComposer.NormalizeLevel(level);
        var normalized = NormalizeAtomicParams(atomic, level);
        if (normalized.Desync is not ("fake" or "multisplit" or "multidisorder" or "fakedsplit" or "fakeddisorder" or "hostfakesplit" or "syndata" or "fake+multisplit" or "fake+multidisorder" or "fake+fakedsplit" or "syndata+multisplit" or "syndata+fakeddisorder"))
            throw new ArgumentException($"Неподдерживаемый метод desync winws2: {atomic.Desync}");

        if (string.IsNullOrWhiteSpace(normalized.Pos) || !Regex.IsMatch(normalized.Pos, @"^[a-zA-Z0-9_+,-]+$", RegexOptions.CultureInvariant))
            throw new ArgumentException($"Некорректная позиция split pos='{atomic.Pos}'.");
        if (normalized.Desync is "fakedsplit" or "fakeddisorder" or "fake+fakedsplit" or "syndata+fakeddisorder" && normalized.Pos.Contains(','))
            throw new ArgumentException($"{normalized.Desync} поддерживает только одну позицию pos.");

        if (!IsAllowedBlob(normalized.Blob))
            throw new ArgumentException($"Неизвестный blob '{atomic.Blob}'.");
        if (!IsAllowedBlob(normalized.QuicBlob))
            throw new ArgumentException($"Неизвестный QUIC blob '{atomic.QuicBlob}'.");
        if (normalized.SeqOvlPattern is not null && !IsAllowedBlob(normalized.SeqOvlPattern))
            throw new ArgumentException($"Неизвестный seqovl_pattern '{atomic.SeqOvlPattern}'.");

        if (normalized.Cutoff is not ("-n2" or "-n3" or "-n4" or "-n6" or "-n8" or "-d2" or "<s1"))
            throw new ArgumentException($"Недопустимый cutoff '{atomic.Cutoff}'.");
        if (normalized.QuicCutoff is not ("-d2" or "-n3" or "-n4" or "-n8"))
            throw new ArgumentException($"Недопустимый QUIC cutoff '{atomic.QuicCutoff}'.");

        if (normalized.Repeats < 0 || normalized.Repeats > AdvisorStrategyPolicy.MaxTcpRepeats(level))
            throw new ArgumentException($"Число повторов TCP ({normalized.Repeats}) выходит за пределы уровня '{level}'.");
        if (normalized.QuicRepeats is < 1 or > 6)
            throw new ArgumentException($"Число повторов QUIC ({normalized.QuicRepeats}) вне диапазона 1..6.");
        if (normalized.SeqOvl < 0 || normalized.SeqOvl > AdvisorStrategyPolicy.MaxOverlap(level))
            throw new ArgumentException($"Перекрытие seqovl ({normalized.SeqOvl}) выходит за пределы уровня '{level}'.");
        if (level == "light" && normalized.Desync.Contains("syndata", StringComparison.Ordinal))
            throw new ArgumentException("syndata запрещён на лёгком уровне.");

        if (normalized.Fooling != "none" && !Regex.IsMatch(normalized.Fooling, @"^(?:tcp_ack=-?\d+|tcp_seq=-?\d+|tcp_ts=-?\d+|tcp_ts_up|tcp_md5|badsum)(?::(?:tcp_ack=-?\d+|tcp_seq=-?\d+|tcp_ts=-?\d+|tcp_ts_up|tcp_md5|badsum))*$", RegexOptions.CultureInvariant))
            throw new ArgumentException($"Некорректный модификатор fooling='{normalized.Fooling}'.");

        if (normalized.Ttl != "none" && !Regex.IsMatch(normalized.Ttl, @"^(?:ip_ttl=(?:[1-9]\d?|1\d\d|2[0-4]\d|25[0-5])|ip_autottl=-?\d+,\d+-\d+)$", RegexOptions.CultureInvariant))
            throw new ArgumentException($"Некорректный TTL '{normalized.Ttl}'.");
        if (normalized.QuicTtl != "none" && !Regex.IsMatch(normalized.QuicTtl, @"^(?:ip_ttl=(?:[1-9]\d?|1\d\d|2[0-4]\d|25[0-5])|ip_autottl=-?\d+,\d+-\d+)$", RegexOptions.CultureInvariant))
            throw new ArgumentException($"Некорректный QUIC TTL '{normalized.QuicTtl}'.");

        if (normalized.TlsMod != "none" && !Regex.IsMatch(normalized.TlsMod, @"^(?:rnd|rndsni|dupsid|padencap|sni=[a-zA-Z0-9.-]+)(?:,(?:rnd|rndsni|dupsid|padencap|sni=[a-zA-Z0-9.-]+))*$", RegexOptions.CultureInvariant))
            throw new ArgumentException($"Некорректный tls_mod='{normalized.TlsMod}'.");

        if (normalized.QuicMode is not ("fake" or "ipfrag" or "fake+ipfrag"))
            throw new ArgumentException($"Некорректный QUIC-режим '{normalized.QuicMode}'.");
        if (normalized.QuicIpFragPos < 8 || normalized.QuicIpFragPos % 8 != 0 || normalized.QuicIpFragPos > 512)
            throw new ArgumentException($"Позиция IP-фрагментации QUIC ({normalized.QuicIpFragPos}) должна быть кратна 8.");
    }

    public static Winws2AtomicParams NormalizeAtomicParams(Winws2AtomicParams p, string level)
    {
        var repeats = Math.Clamp(p.Repeats, 0, AdvisorStrategyPolicy.MaxTcpRepeats(WinwsProfileComposer.NormalizeLevel(level)));
        if (p.Desync is "multisplit" or "multidisorder") repeats = 0;
        else if (repeats == 0) repeats = Math.Min(2, AdvisorStrategyPolicy.MaxTcpRepeats(level));

        var pos = p.Pos;
        if (p.Desync is "fakedsplit" or "fakeddisorder" or "fake+fakedsplit" or "syndata+fakeddisorder" && pos.Contains(','))
            pos = pos.Split(',')[0];

        return p with
        {
            Pos = pos,
            Repeats = repeats,
            QuicRepeats = Math.Clamp(p.QuicRepeats, 1, 6),
            SeqOvl = p.Desync.Contains("multisplit", StringComparison.Ordinal) ? Math.Clamp(p.SeqOvl, 0, AdvisorStrategyPolicy.MaxOverlap(level)) : 0,
            SeqOvlPattern = p.Desync.Contains("multisplit", StringComparison.Ordinal) && p.SeqOvl > 0 ? (p.SeqOvlPattern ?? p.Blob) : null
        };
    }

    public static string RenderTcpDesync(Winws2AtomicParams atomic, bool https, string level)
    {
        var p = NormalizeAtomicParams(atomic, level);
        ValidateAtomicParams(p, level);
        if (!https)
        {
            return "--payload=http_req --out-range=-n3 --lua-desync=multisplit:pos=method+2";
        }

        var parts = new List<string>();
        var foolingArgs = BuildFoolingTokens(p.Fooling, p.Ttl);
        var tlsModArg = p.TlsMod != "none" ? $":tls_mod={p.TlsMod}" : string.Empty;
        var ipIdArg = !string.IsNullOrWhiteSpace(p.IpId) ? $":ip_id={p.IpId}" : string.Empty;
        var effectiveRepeats = Math.Max(1, p.Repeats);

        if (p.Desync.StartsWith("syndata", StringComparison.Ordinal))
        {
            var synArgs = new List<string> { $"blob={p.Blob}" };
            if (p.TlsMod != "none") synArgs.Add($"tls_mod={p.TlsMod}");
            synArgs.AddRange(foolingArgs);
            parts.Add($"--payload=empty --out-range=<s1 --lua-desync=syndata:{string.Join(':', synArgs)}");
        }

        var tlsActions = new List<string>();
        if (p.Desync is "fake" or "fake+multisplit" or "fake+multidisorder" or "fake+fakedsplit" or "syndata+fakeddisorder")
        {
            var fakeArgs = new List<string> { $"blob={p.Blob}", $"repeats={effectiveRepeats}" };
            fakeArgs.AddRange(foolingArgs);
            if (!string.IsNullOrEmpty(tlsModArg)) fakeArgs.Add(tlsModArg.TrimStart(':'));
            if (!string.IsNullOrEmpty(ipIdArg)) fakeArgs.Add(ipIdArg.TrimStart(':'));
            tlsActions.Add($"--lua-desync=fake:{string.Join(':', fakeArgs)}");
        }

        switch (p.Desync)
        {
            case "multisplit":
            case "fake+multisplit":
            case "syndata+multisplit":
            {
                var splitArgs = new List<string> { $"pos={p.Pos}" };
                if (p.SeqOvl > 0)
                {
                    splitArgs.Add($"seqovl={p.SeqOvl}");
                    splitArgs.Add($"seqovl_pattern={p.SeqOvlPattern ?? p.Blob}");
                }
                if (!string.IsNullOrEmpty(ipIdArg)) splitArgs.Add(ipIdArg.TrimStart(':'));
                tlsActions.Add($"--lua-desync=multisplit:{string.Join(':', splitArgs)}");
                break;
            }
            case "multidisorder":
            case "fake+multidisorder":
            {
                var disorderArgs = new List<string> { $"pos={p.Pos}" };
                if (!string.IsNullOrEmpty(ipIdArg)) disorderArgs.Add(ipIdArg.TrimStart(':'));
                tlsActions.Add($"--lua-desync=multidisorder:{string.Join(':', disorderArgs)}");
                break;
            }
            case "fakedsplit":
            case "fake+fakedsplit":
            {
                var fakedArgs = new List<string> { $"pos={p.Pos}", "pattern=0x00", $"repeats={effectiveRepeats}" };
                fakedArgs.AddRange(foolingArgs);
                tlsActions.Add($"--lua-desync=fakedsplit:{string.Join(':', fakedArgs)}");
                break;
            }
            case "fakeddisorder":
            case "syndata+fakeddisorder":
            {
                var fakedArgs = new List<string> { $"pos={p.Pos}", "pattern=0x00", $"repeats={effectiveRepeats}" };
                fakedArgs.AddRange(foolingArgs);
                tlsActions.Add($"--lua-desync=fakeddisorder:{string.Join(':', fakedArgs)}");
                break;
            }
            case "hostfakesplit":
            {
                var host = p.TlsMod.Contains("sni=", StringComparison.Ordinal)
                    ? p.TlsMod.Split(',').First(m => m.StartsWith("sni=", StringComparison.Ordinal))[4..]
                    : "www.google.com";
                var hostArgs = new List<string> { $"host={host}", "midhost=midsld", $"repeats={effectiveRepeats}" };
                hostArgs.AddRange(foolingArgs);
                if (!string.IsNullOrEmpty(ipIdArg)) hostArgs.Add(ipIdArg.TrimStart(':'));
                tlsActions.Add($"--lua-desync=hostfakesplit:{string.Join(':', hostArgs)}");
                break;
            }
        }

        if (tlsActions.Count > 0)
            parts.Add($"--payload=tls_client_hello --out-range={p.Cutoff} {string.Join(' ', tlsActions)}");

        return string.Join(' ', parts);
    }

    public static string RenderQuicDesync(Winws2AtomicParams atomic, string level)
    {
        var p = NormalizeAtomicParams(atomic, level);
        ValidateAtomicParams(p, level);

        var actions = new List<string>();
        var ttlTokens = BuildFoolingTokens("none", p.QuicTtl);
        if (p.QuicMode is "fake" or "fake+ipfrag")
        {
            var fakeArgs = new List<string> { $"blob={p.QuicBlob}", $"repeats={p.QuicRepeats}" };
            fakeArgs.AddRange(ttlTokens);
            actions.Add($"--lua-desync=fake:{string.Join(':', fakeArgs)}");
        }
        if (p.QuicMode is "ipfrag" or "fake+ipfrag")
        {
            actions.Add($"--lua-desync=send:ipfrag:ipfrag_pos_udp={p.QuicIpFragPos}");
            actions.Add("--lua-desync=drop");
        }

        return $"--filter-l7=quic --payload=quic_initial --out-range={p.QuicCutoff} {string.Join(' ', actions)}";
    }

    public static string ComposeCatalogRule(string rule, string id, string level)
    {
        var tcp = rule.Contains("--filter-tcp=", StringComparison.Ordinal);
        var filterPrefix = StripDesyncFromRule(rule);

        if (id.StartsWith("quic-v2-", StringComparison.Ordinal))
        {
            if (tcp)
                throw new ArgumentException($"QUIC-стратегия '{id}' не может применяться к TCP-правилу.");
            var q = FindQuic(id) ?? throw new ArgumentException($"Неизвестная QUIC-стратегия: {id}");
            var atomic = new Winws2AtomicParams(
                QuicRepeats: q.Repeats,
                QuicBlob: q.Blob,
                QuicCutoff: q.Cutoff,
                QuicTtl: q.Ttl,
                QuicMode: q.Mode,
                QuicIpFragPos: q.IpFragPos);
            return $"{StripL7FromRule(filterPrefix)} {RenderQuicDesync(atomic, level)}".Trim();
        }

        var entry = Require(id, level);
        if (tcp)
        {
            var https = !rule.Contains("--filter-tcp=80 ", StringComparison.Ordinal);
            return $"{filterPrefix} {RenderTcpDesync(entry.Atomic, https, level)}".Trim();
        }

        var quicEntry = FindQuic(entry.QuicId);
        var quicAtomic = quicEntry is null
            ? entry.Atomic
            : entry.Atomic with
            {
                QuicMode = quicEntry.Mode,
                QuicBlob = quicEntry.Blob,
                QuicRepeats = quicEntry.Repeats,
                QuicCutoff = quicEntry.Cutoff,
                QuicTtl = quicEntry.Ttl,
                QuicIpFragPos = quicEntry.IpFragPos
            };
        return $"{StripL7FromRule(filterPrefix)} {RenderQuicDesync(quicAtomic, level)}".Trim();
    }

    public static IEnumerable<AdvisorStrategySpec> Candidates(AdvisorStrategySpec control, AdvisorRequest request, IReadOnlyList<AdvisorServiceEvidence> evidence)
    {
        var queues = request.Services.Where(s => s is "youtube" or "discord" or "roblox" || s.StartsWith("site-rule:", StringComparison.Ordinal)).Select(service =>
        {
            var measured = evidence.FirstOrDefault(e => e.Service == service);
            if (measured?.Confirmed == true || measured?.SystemDnsReady == false || measured?.Groups?.Any(g => g.Id == "dns" && g.State != "confirmed") == true)
                return new Queue<AdvisorStrategySpec>();
            var queue = new Queue<AdvisorStrategySpec>();
            if (service == "discord")
            {
                queue.Enqueue(control with { EngineVersion = (int)EngineKind.WinwsV2, Discord = "discord-startup-media" });
                queue.Enqueue(control with { EngineVersion = (int)EngineKind.WinwsV2, Discord = "discord-startup" });
                queue.Enqueue(control with { EngineVersion = (int)EngineKind.WinwsV2, Discord = "discord-media" });
            }
            foreach (var spec in Ordered(request.Level, measured?.Groups).Select(e => service switch
            {
                "youtube" => control with { EngineVersion = (int)EngineKind.WinwsV2, YouTube = e.Id, YouTubeParameters = null },
                "discord" => control with { EngineVersion = (int)EngineKind.WinwsV2, Discord = e.Id },
                "roblox" => control with { EngineVersion = (int)EngineKind.WinwsV2, Roblox = e.Id },
                _ => control with
                {
                    EngineVersion = (int)EngineKind.WinwsV2,
                    SiteStrategies = new SiteStrategyMap(control.SiteStrategies ?? []) { [service[10..]] = e.Id }
                }
            }))
                queue.Enqueue(spec);
            return queue;
        }).ToArray();

        while (queues.Any(q => q.Count > 0))
            foreach (var queue in queues)
                if (queue.TryDequeue(out var candidate))
                    yield return candidate;
    }

    internal static string StripDesyncFromRule(string rule)
    {
        var cleaned = StripDesyncRegex().Replace(rule, " ");
        return Regex.Replace(cleaned, @"\s{2,}", " ").Trim();
    }

    internal static string StripL7FromRule(string rule)
    {
        var cleaned = Regex.Replace(rule, @"--filter-l7=\S+", " ", RegexOptions.CultureInvariant);
        return Regex.Replace(cleaned, @"\s{2,}", " ").Trim();
    }

    private static List<string> BuildFoolingTokens(string fooling, string ttl)
    {
        var tokens = new List<string>();
        if (!string.IsNullOrWhiteSpace(fooling) && fooling != "none")
            tokens.AddRange(fooling.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (!string.IsNullOrWhiteSpace(ttl) && ttl != "none")
            tokens.Add(ttl);
        return tokens;
    }

    private static bool IsAllowedBlob(string blob) =>
        Winws2CommandValidator.BuiltInBlobs.Contains(blob) ||
        Winws2CommandValidator.KnownBlobsLuaFiles.ContainsKey(blob) ||
        Regex.IsMatch(blob, @"^0x(?:[0-9a-fA-F]{2})+$", RegexOptions.CultureInvariant);

    [GeneratedRegex(@"(?:--payload=\S+|--out-range=\S+|--in-range=\S+|--lua-desync=\S+|--new(?:=\S+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex StripDesyncRegex();
}
