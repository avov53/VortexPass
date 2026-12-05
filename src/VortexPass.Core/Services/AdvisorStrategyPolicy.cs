using System.Text.Json;
using VortexPass.Core.Models;

namespace VortexPass.Core.Services;

public static class AdvisorStrategyPolicy
{
    public static readonly string[] Levels = ["light", "moderate", "medium", "complex", "aggressive"];
    public static string[] Blocks(string level) => level switch
    {
        "light" => ["baseline", "direct", "minimal", "flowseal-alt9"],
        "moderate" => ["baseline", "direct", "minimal", "split", "flowseal-alt9", "flowseal-general", "flowseal-alt2"],
        _ => ["baseline", "direct", "minimal", "split", "disorder", "flowseal-alt9", "flowseal-general", "flowseal-alt2", "flowseal-fake-tls"]
    };
    public static int MaxTcpRepeats(string level) => level switch
    { "light" => 2, "moderate" => 4, "medium" => 6, "complex" => 8, "aggressive" => 10, _ => 0 };
    public static string[] YoutubeBlocks(string level) => level == "light" ? [..Blocks(level), "youtube-segment", "personalized"] : [..Blocks(level), "youtube-tls", "youtube-segment", "personalized"];
    public static int MaxOverlap(string level) => level switch
    { "light" => 256, "moderate" => 568, "medium" => 681, "complex" => 873, "aggressive" => 1024, _ => 0 };

    public static bool CanReuseStored(AdvisorStrategySpec? spec, string level, string storedNetwork, string network, int version)
    {
        if (spec is null || string.IsNullOrWhiteSpace(network) || storedNetwork != network || version != RouteProbePolicy.Version) return false;
        try { Validate(spec, level); return true; }
        catch (ArgumentException) { return false; }
    }

    public static void Validate(AdvisorStrategySpec spec, string selectedLevel, bool allowExperimental = true)
    {
        if (!Levels.Contains(selectedLevel, StringComparer.Ordinal) || spec.Level != selectedLevel)
            throw new ArgumentException("ИИ не может менять выбранный уровень.");
        if (spec.Tuning is < 0 or > 3) throw new ArgumentException("Недопустимая настройка стратегии.");
        if (spec.RouteTemplate is not ("inherit" or "standard" or "narrow") || spec.YouTubeTransport is not ("inherit" or "auto" or "quic" or "http2") ||
            spec.DiscordVoice is not ("inherit" or "direct" or "minimal" or "off"))
            throw new ArgumentException("Недопустимый транспорт или шаблон маршрута.");
        var blocks = Blocks(selectedLevel);
        if((spec.YouTube=="personalized")!=(spec.YouTubeParameters is not null))throw new ArgumentException("Индивидуальный блок YouTube требует собственных параметров");
        if(spec.YouTubeParameters is {} yp)YoutubeParametersPolicy.Validate(yp,selectedLevel);
        bool Catalog(string id){if(!StrategyCatalog.IsCatalog(id))return false;StrategyCatalog.ValidateCatalogId(id,selectedLevel);return true;}
        if(spec.SiteStrategies is {} sites&&(sites.Count>50||sites.Any(p=>!Guid.TryParse(p.Key,out _)||!Catalog(p.Value))))throw new ArgumentException("Недопустимый вариант пользовательского сайта");
        if(spec.Roblox is not ("baseline" or "minimal" or "split" or "disorder")&&!Catalog(spec.Roblox))throw new ArgumentException("Недопустимый блок контента Roblox.");
        if (!(YoutubeBlocks(selectedLevel).Contains(spec.YouTube, StringComparer.Ordinal)||Catalog(spec.YouTube)) || (spec.Discord is "discord-startup" or "discord-media" or "discord-startup-media" ? new[] { spec.Telegram, spec.Roblox } : new[] { spec.Discord, spec.Telegram, spec.Roblox }).Any(x => !blocks.Contains(x, StringComparer.Ordinal)&&!Catalog(x)))
            throw new ArgumentException("Модель предложила неизвестный блок стратегии.");
        if (!allowExperimental && spec.Experimental) throw new ArgumentException("Новые параметры разрешены только после проверки готовых блоков.");
        if (spec.TcpRepeats is { } tcp && (tcp < 1 || tcp > MaxTcpRepeats(selectedLevel)) ||
            spec.QuicRepeats is { } quic && (quic < 1 || quic > 4) ||
            spec.Overlap is { } overlap && (overlap < 0 || overlap > MaxOverlap(selectedLevel)))
            throw new ArgumentException("Параметры модели вышли за пределы выбранного уровня.");
    }

    public static string NormalizeProvider(string? provider)
    {
        var value = (provider ?? string.Empty).Trim();
        if (value.Length is < 1 or > 80 || value.Any(ch => char.IsControl(ch)))
            throw new ArgumentException("Укажите провайдера (до 80 символов). Например, Т2 или Ростелеком.");
        return value;
    }

    public static IReadOnlyList<AdvisorStrategySpec> ParseModelOutput(string json, string selectedLevel, bool experimental)
    {
        var specs = JsonSerializer.Deserialize<List<AdvisorStrategySpec>>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true, UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow })
            ?? throw new JsonException("Модель вернула пустой результат.");
        if (specs.Count is < 1 or > 3) throw new JsonException("Модель должна предложить от одного до трёх вариантов.");
        specs=specs.Select(s=>s.YouTubeParameters is {} p?s with{YouTubeParameters=YoutubeParametersPolicy.Normalize(p)}:s).ToList();
        foreach (var spec in specs) Validate(spec, selectedLevel, experimental);
        return specs.DistinctBy(x => x.Key).ToArray();
    }

    public static IReadOnlyList<AdvisorStrategySpec> FilterValidCandidatesOrFallback(
        IEnumerable<AdvisorStrategySpec> proposed,
        AdvisorRequest request,
        AdvisorStrategySpec control,
        IReadOnlyList<AdvisorServiceEvidence> evidence,
        string? binDirectory = null)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { control.Key };
        var valid = new List<AdvisorStrategySpec>();
        var targetEngine = DpiEngineRegistry.Get(DpiEngineRegistry.NormalizeVersion(request.EngineVersion));

        bool TryAdd(AdvisorStrategySpec spec, bool checkFiles)
        {
            var projected = StrategyCatalog.Project(control, spec) with { EngineVersion = request.EngineVersion };
            if (!seen.Add(projected.Key))
                return false;

            try
            {
                Validate(projected, request.Level, allowExperimental: true);
                var previewCommand = targetEngine.Compose(new DpiComposeRequest(
                    new BypassProfileSettings
                    {
                        YouTube = request.Services.Contains("youtube"),
                        Discord = request.Services.Contains("discord"),
                        TelegramWeb = request.Services.Contains("telegram"),
                        GameFilter = request.Services.Contains("roblox")
                    },
                    request.Level,
                    new GameFilterSettings { SelectedGames = request.Services.Contains("roblox") ? ["roblox"] : [] },
                    AdvisorStrategy: projected));
                if (!string.IsNullOrWhiteSpace(previewCommand))
                {
                    var validation = targetEngine.ValidateCommand(previewCommand, binDirectory, checkFilesExist: checkFiles && !string.IsNullOrWhiteSpace(binDirectory));
                    if (!validation.IsValid)
                        return false;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return false;
            }

            valid.Add(projected);
            return true;
        }

        foreach (var item in proposed)
            TryAdd(item, checkFiles: false);

        if (valid.Count == 0)
        {
            foreach (var fallback in Winws2StrategyCatalog.Candidates(control, request, evidence))
            {
                if (TryAdd(fallback, checkFiles: false) && valid.Count >= 3)
                    break;
            }
        }

        return valid;
    }

    public static string ModelSchema(string level, bool experimental, bool youtubePersonalization=false,int youtubeCandidateLimit=2)
    {
        if (youtubePersonalization)
        {
            return JsonSerializer.Serialize(new
            {
                type = "array",
                minItems = 1,
                maxItems = youtubeCandidateLimit,
                items = new
                {
                    type = "object",
                    additionalProperties = false,
                    properties = new
                    {
                        t = new { type = "integer", @enum = level == "light" ? new[] { 0, 1 } : new[] { 0, 1, 2, 3, 4, 5 } },
                        s = new { type = "integer", @enum = new[] { 0, 1, 2 } },
                        h = new { type = "integer", @enum = new[] { 0, 1, 2 } },
                        f = new { type = "integer", @enum = level == "light" ? new[] { 0 } : new[] { 0, 1, 2, 3, 4 } },
                        c = new { type = "integer", @enum = new[] { 0, 1, 2 } },
                        qm = new { type = "integer", @enum = new[] { 0, 1 } },
                        r = new { type = "integer", @enum = new[] { 1, 2, 4, 6 }.Where(n => n <= MaxTcpRepeats(level)).ToArray() },
                        q = new { type = "integer", @enum = new[] { 1, 2, 3, 4 } }
                    },
                    required = new[] { "t", "s", "r", "q", "h", "f", "c" }
                }
            });
        }

        var v2Choices = Winws2StrategyCatalog.Ordered(level, null).Take(10).Select(e => e.Id)
            .Concat(["quic-v2-fake-r2", "quic-v2-ipfrag8"])
            .ToArray();
        object choice = new { type = "string", @enum = Blocks(level).Concat(v2Choices).Distinct().ToArray() };
        var properties = new Dictionary<string, object>
        {
            ["level"] = new { type = "string", @enum = new[] { level } },
            ["tuning"] = new { type = "integer", @enum = new[] { 0, 1, 2, 3 } },
            ["youTube"] = new { type = "string", @enum = YoutubeBlocks(level).Where(b => b != "personalized").Concat(v2Choices).Distinct().ToArray() },
            ["discord"] = choice,
            ["telegram"] = choice,
            ["routeTemplate"] = new { type = "string", @enum = new[] { "standard", "narrow" } },
            ["youTubeTransport"] = new { type = "string", @enum = new[] { "auto", "quic", "http2" } },
            ["discordVoice"] = new { type = "string", @enum = new[] { "direct", "minimal", "off" } }
        };
        if (experimental)
        {
            properties["tcpRepeats"] = new { type = "integer", @enum = Enumerable.Range(1, MaxTcpRepeats(level)).ToArray() };
            properties["quicRepeats"] = new { type = "integer", @enum = new[] { 1, 2, 3, 4 } };
            properties["overlap"] = new { type = "integer", @enum = new[] { 0, Math.Min(256, MaxOverlap(level)), MaxOverlap(level) }.Distinct().ToArray() };
        }
        return JsonSerializer.Serialize(new { type = "array", minItems = 1, maxItems = 3,
            items = new { type = "object", additionalProperties = false, properties, required = properties.Keys.ToArray() } });
    }

    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    private sealed record YoutubeProposal(
        [property:System.Text.Json.Serialization.JsonRequired]int T,
        [property:System.Text.Json.Serialization.JsonRequired]int S,
        [property:System.Text.Json.Serialization.JsonRequired]int R,
        [property:System.Text.Json.Serialization.JsonRequired]int Q,
        int H=0,
        int F=0,
        int C=1,
        int Qm=0);

    public static IReadOnlyList<AdvisorStrategySpec> ParseYoutubeOutput(string json,AdvisorRequest request)
    {
        var proposals=JsonSerializer.Deserialize<List<YoutubeProposal>>(json,new JsonSerializerOptions{PropertyNameCaseInsensitive=true})??throw new JsonException("Нет индивидуальных предложений");
        if(proposals.Count<1||proposals.Count>(request.SearchMode=="extended"?5:2))throw new JsonException("Слишком много индивидуальных вариантов для режима поиска");
        if(proposals.Any(p=>p.H is <0 or >2||p.T is <0 or >5||p.S is <0 or >2||p.F is <0 or >4||p.C is <0 or >2||p.Qm is <0 or >1||!new[]{1,2,4,6}.Contains(p.R)))
            throw new JsonException("Недопустимые коды индивидуальных параметров");

        var desyncNames = new[] { "multisplit", "multidisorder", "fake+multisplit", "fake+multidisorder", "fakedsplit", "syndata+fakeddisorder" };
        var posNames = new[] { "1", "midsld", "1,midsld" };
        var blobNames = new[] { ("fake_tls_google", "www.google.com", "google"), ("fake_tls_max", "max.ru", "max"), ("fake_tls_4pda", "4pda.to", "4pda") };
        var foolings = new[] { ("none", "none"), ("tcp_ack=-66000:tcp_ts_up", "none"), ("tcp_ts=-1000", "none"), ("none", "ip_autottl=-2,3-20"), ("tcp_md5", "none") };
        var cutoffs = new[] { "-n2", "-n3", "-n4" };

        var accepted = new List<AdvisorStrategySpec>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in proposals)
        {
            var isExtendedAtomic = p.T >= 4 || p.F != 0 || p.C != 1 || p.Qm != 0;
            YoutubeParameters yp;
            if (!isExtendedAtomic && p.T <= 3)
            {
                yp = YoutubeParametersPolicy.Normalize(new(
                    new[] { "split", "disorder", "fakeSplit", "fakeDisorder" }[p.T],
                    new[] { "firstByte", "sni", "firstAndSni" }[p.S],
                    p.R, p.Q,
                    new[] { "google", "max", "4pda" }[p.H]));
            }
            else
            {
                var desync = desyncNames[p.T];
                var (blob, sni, tplId) = blobNames[p.H];
                var (fooling, ttl) = foolings[p.F];
                var usesFake = desync.Contains("fake", StringComparison.Ordinal) || desync.Contains("syndata", StringComparison.Ordinal);
                var atomic = Winws2StrategyCatalog.NormalizeAtomicParams(new Winws2AtomicParams(
                    Desync: desync,
                    Pos: posNames[p.S],
                    Blob: blob,
                    TlsMod: usesFake ? $"rnd,dupsid,sni={sni}" : "none",
                    Fooling: usesFake ? fooling : "none",
                    Ttl: usesFake ? ttl : "none",
                    Repeats: usesFake ? p.R : 0,
                    Cutoff: cutoffs[p.C],
                    QuicRepeats: p.Q,
                    QuicBlob: "fake_quic_google",
                    QuicCutoff: "-d2",
                    QuicMode: p.Qm == 1 ? "fake+ipfrag" : "fake"), request.Level);
                yp = YoutubeParametersPolicy.Normalize(new(TemplateId: tplId, Winws2: atomic));
            }

            var candidate = new AdvisorStrategySpec
            {
                EngineVersion = request.EngineVersion,
                Level = request.Level,
                Tuning = request.PreferredTuning,
                YouTube = "personalized",
                YouTubeParameters = yp
            };
            try
            {
                Validate(candidate, request.Level);
                if (seenKeys.Add(candidate.Key))
                    accepted.Add(candidate);
            }
            catch (ArgumentException) { }
        }

        if (accepted.Count == 0)
            throw new ArgumentException("Все предложения модели оказались несовместимыми с выбранным уровнем winws2.");
        return accepted;
    }
}
