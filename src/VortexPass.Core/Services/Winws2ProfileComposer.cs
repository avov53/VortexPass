using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using VortexPass.Core.Models;

namespace VortexPass.Core.Services;

/// <summary>
/// Builds zapret2 (winws2) command lines using WinDivert out/in filters,
/// Lua init scripts, --new profile separators, and --lua-desync chains.
/// Strictly excludes UDP port 53 to keep DNSGuard isolated.
/// </summary>
public static partial class Winws2ProfileComposer
{
    public const string EngineVersion = Winws2StrategyCatalog.EngineVersion;
    public const string WarpIngressIps = WinwsProfileComposer.WarpIngressIps;
    private const string PhasmophobiaVoiceUdpPorts = "5055-5058,27000-27002,12000-65000";

    private static readonly string[] LuaInitRelativePaths =
    [
        Path.Combine("lua", "zapret-lib.lua"),
        Path.Combine("lua", "zapret-antidpi.lua"),
        Path.Combine("lua", "zapret-auto.lua"),
        Path.Combine("lua", "zapret-obfs.lua"),
        Path.Combine("lua", "zapret-pcap.lua"),
        Path.Combine("lua", "blobs.lua")
    ];

    public static readonly string WarpBootstrapCommand = ComposeWarpBootstrap("aggressive");

    public static string Compose(BypassProfileSettings profiles, string level) =>
        Compose(profiles, level, new GameFilterSettings(), null, null, 0);

    public static string Compose(DpiComposeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Compose(
            request.Profiles,
            request.Level,
            request.GameFilter,
            request.CustomBypassListPath,
            request.ExclusionListPath,
            request.Tuning,
            request.IncludeWarpBootstrap,
            request.WarpCompatibilityMode,
            request.MobileCompatibilityMode,
            request.YoutubeTransport,
            request.DiscordVoiceMode,
            request.TelegramStrategy,
            request.YoutubeMobileStrategy,
            request.DiscordMobileStrategy,
            request.AdvisorStrategy,
            request.SiteRules);
    }

    public static string ComposeWarpBootstrap(string tcpMode = "default")
    {
        var warpList = QuoteWinwsPath("files\\list-warp.txt");
        if (tcpMode == "strong")
        {
            var strongRules = new List<string>
            {
                $"--filter-tcp=443 --hostlist={warpList} --payload=tls_client_hello --out-range=-n3 --lua-desync=fake:blob=fake_tls_google:repeats=6:tcp_ack=-66000:tcp_ts_up:tls_mod=rnd,dupsid,sni=www.google.com --lua-desync=multidisorder:pos=1,midsld",
                $"--filter-tcp=443 --ipset-ip={WarpIngressIps} --payload=tls_client_hello --out-range=-n3 --lua-desync=multidisorder:pos=1,midsld",
                $"--filter-udp=443 --ipset-ip={WarpIngressIps} --filter-l7=quic,unknown --payload=quic_initial,unknown --out-range=-n8 --lua-desync=fake:blob=fake_quic_google:repeats=6",
                $"--filter-udp=2408 --ipset-ip={WarpIngressIps} --payload=wireguard_initiation,unknown --out-range=-n8 --lua-desync=fake:blob=fake_wireguard:repeats=6"
            };
            return AssembleCommand("443", "443,2408", strongRules, luaRootDirectory: null);
        }

        var tcpTlsStrategy = tcpMode switch
        {
            "aggressive" =>
                "--payload=tls_client_hello --out-range=-n3 " +
                "--lua-desync=fake:blob=fake_tls_google:repeats=6:tcp_ack=-66000:tcp_ts_up:tls_mod=rnd,dupsid,sni=www.google.com " +
                "--lua-desync=multidisorder:pos=1,midsld",
            "default" => TcpStrategy("moderate", 0, "681", "google"),
            "split" => "--payload=tls_client_hello --out-range=-n3 --lua-desync=multisplit:pos=1,midsld",
            "disorder" => "--payload=tls_client_hello --out-range=-n3 --lua-desync=multidisorder:pos=1,midsld",
            _ => throw new ArgumentOutOfRangeException(nameof(tcpMode))
        };

        var rules = new List<string>
        {
            $"--filter-tcp=443 --hostlist={warpList} {tcpTlsStrategy}",
            $"--filter-udp=443 --hostlist={warpList} --filter-l7=quic --payload=quic_initial --out-range=-d2 --lua-desync=fake:blob=fake_quic_google:repeats=3",
            $"--filter-udp=2408 --ipset-ip={WarpIngressIps} --payload=wireguard_initiation,unknown --out-range=-d2 --lua-desync=fake:blob=fake_wireguard:repeats=3"
        };

        return AssembleCommand("443", "443,2408", rules, luaRootDirectory: null);
    }

    public static string Compose(
        BypassProfileSettings profiles,
        string level,
        GameFilterSettings gameFilter,
        string? customBypassListPath,
        string? exclusionListPath,
        int tuning = 0,
        bool includeWarpBootstrap = false,
        bool warpCompatibilityMode = false,
        bool mobileCompatibilityMode = false,
        string youtubeTransport = "auto",
        string discordVoiceMode = "auto",
        string telegramStrategy = "strong",
        string youtubeMobileStrategy = "primary",
        string discordMobileStrategy = "primary",
        AdvisorStrategySpec? advisorStrategy = null,
        IReadOnlyList<SiteRule>? siteRules = null)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(gameFilter);

        var normalizedLevel = WinwsProfileComposer.NormalizeLevel(level);
        var normalizedTuning = WinwsProfileComposer.NormalizeTuning(tuning);
        var baseTuning = normalizedTuning;

        if (advisorStrategy is not null)
        {
            AdvisorStrategyPolicy.Validate(advisorStrategy, normalizedLevel);
            normalizedTuning = WinwsProfileComposer.NormalizeTuning(advisorStrategy.Tuning);
            if (advisorStrategy.RouteTemplate != "inherit") mobileCompatibilityMode = advisorStrategy.RouteTemplate == "narrow";
            if (advisorStrategy.YouTubeTransport != "inherit") youtubeTransport = advisorStrategy.YouTubeTransport;
            if (advisorStrategy.DiscordVoice != "inherit") discordVoiceMode = advisorStrategy.DiscordVoice;
        }

        level = normalizedLevel;
        tuning = normalizedTuning;

        var includeYouTubeWeb = profiles.YouTube || profiles.Web;
        var includeDiscordWeb = profiles.Discord || profiles.Web;
        var includeTelegramWeb = profiles.TelegramWeb && !warpCompatibilityMode;
        var includeTelegramDesktop = profiles.Telegram && !warpCompatibilityMode;
        var normalizedVoiceMode = WinwsProfileComposer.NormalizeDiscordVoiceMode(discordVoiceMode);
        var includeDiscordVoice = profiles.Discord && (normalizedVoiceMode == "minimal" || normalizedVoiceMode == "auto" && !mobileCompatibilityMode);
        var includePhasmophobia = profiles.GameFilter && gameFilter.SelectedGames.Contains("phasmophobia", StringComparer.OrdinalIgnoreCase);
        var includeRoblox = profiles.GameFilter && gameFilter.SelectedGames.Contains("roblox", StringComparer.OrdinalIgnoreCase);
        var includeDeadByDaylight = profiles.GameFilter && gameFilter.SelectedGames.Contains("deadbydaylight", StringComparer.OrdinalIgnoreCase);
        var customRules = SiteRulePolicy.Validate(siteRules);

        if (!includeYouTubeWeb && !includeDiscordWeb && !includeTelegramWeb && !includeTelegramDesktop &&
            !includePhasmophobia && !includeRoblox && !includeDeadByDaylight && !includeWarpBootstrap &&
            string.IsNullOrWhiteSpace(customBypassListPath) && customRules.Count == 0)
        {
            return string.Empty;
        }

        var tcpPorts = new SortedSet<int> { 443 };
        if (includeYouTubeWeb || includeDiscordWeb || includeRoblox || includePhasmophobia ||
            includeDeadByDaylight || !string.IsNullOrWhiteSpace(customBypassListPath) ||
            customRules.Any(r => r.Connection is "direct" or "auto" && r.Protocol != "quic" && SiteRulePolicy.Ports(r.Ports).Contains(80)))
        {
            tcpPorts.Add(80);
        }

        if (includeTelegramDesktop)
            tcpPorts.Add(5222);

        foreach (var r in customRules.Where(r => r.Connection is "direct" or "auto" && r.Protocol != "quic"))
        {
            foreach (var port in SiteRulePolicy.Ports(r.Ports).DefaultIfEmpty(443))
                tcpPorts.Add(port);
        }

        if (includeDiscordVoice)
        {
            foreach (var port in new[] { 2053, 2083, 2087, 2096, 8443 })
                tcpPorts.Add(port);
        }

        var udpPorts = new List<string> { "443" };
        if (includeWarpBootstrap) udpPorts.Add("2408");
        if (includeDiscordVoice)
        {
            udpPorts.Add("19294-19344");
            udpPorts.Add("50000-50100");
        }
        if (includePhasmophobia && (!mobileCompatibilityMode || advisorStrategy?.RouteTemplate == "narrow"))
            udpPorts.Add(PhasmophobiaVoiceUdpPorts);

        var udpFilter = string.Join(',', udpPorts.Distinct(StringComparer.Ordinal));
        if (!Winws2CommandValidator.IsValidPortFilter(udpFilter, forbidPort53: true))
            throw new InvalidOperationException("Порт 53 (DNS) не может попадать в UDP-фильтры winws2.");

        var normalizedYoutubeTransport = WinwsProfileComposer.NormalizeYoutubeTransport(youtubeTransport);
        var baseTcpStrategy = TcpStrategy(normalizedLevel, normalizedTuning, "681", "google");

        var rules = new List<string>();

        if (includeWarpBootstrap)
        {
            AddDomainRules(rules, "files\\list-warp.txt", "moderate", 0, includeHttp: false, includeQuic: true, quicRepeats: 3, exclusionListPath: null);
            rules.Add("--filter-udp=2408 --payload=wireguard_initiation,unknown --out-range=-n3 --lua-desync=fake:blob=fake_wireguard:repeats=3");
        }

        var dnsStrategy = Regex.Replace(TcpStrategy(normalizedLevel == "light" ? "light" : "complex", 0, "681", "google"), @"--out-range=\S+", "--out-range=-n3");
        rules.Add($"--filter-tcp=443 --hostlist={QuoteWinwsPath("files\\list-doh.txt")} {dnsStrategy}");
        rules.Add($"--filter-tcp=443 --ipset={QuoteWinwsPath("files\\list-doh-ipset.txt")} {dnsStrategy}");

        foreach (var item in customRules.Where(r => r.Connection is "auto" or "direct")
            .SelectMany(r => SiteRulePolicy.Domains(r).Select(domain => (Rule: r, Domain: domain)))
            .OrderByDescending(item => item.Domain.Length))
        {
            var r = item.Rule;
            var domains = item.Domain;
            var siteStrategy = advisorStrategy?.SiteStrategies?.GetValueOrDefault(r.Id) ?? r.StrategyId;
            if (r.Protocol != "quic")
            {
                var ports = SiteRulePolicy.Ports(r.Ports);
                if (ports.Length == 0) ports = [443];
                var portFilter = string.Join(',', ports);
                var ruleLevel = normalizedLevel != "light" && r.Connection == "auto" && advisorStrategy?.RouteTemplate == "narrow" ? "moderate" : normalizedLevel;
                var strategy = ports.All(p => p != 80)
                    ? TcpStrategy(ruleLevel, r.Connection == "auto" ? 0 : baseTuning, "681", "google")
                    : HttpSplitStrategy();
                rules.Add($"--filter-tcp={portFilter} --hostlist-domains={domains} {strategy}{ExclusionOption(exclusionListPath)}");
                if (!string.IsNullOrWhiteSpace(siteStrategy))
                    rules[^1] = StrategyCatalog.Compose(rules[^1], siteStrategy, normalizedLevel);
            }
            if (r.Protocol == "quic" || r.Protocol == "auto" && (string.IsNullOrEmpty(r.Ports) || SiteRulePolicy.Ports(r.Ports).Contains(443)) && !r.Components.Any(c => c is "voice" or "game"))
            {
                rules.Add($"--filter-udp=443 --hostlist-domains={domains} --filter-l7=quic --payload=quic_initial --out-range=-d2 --lua-desync=fake:blob=fake_quic_google:repeats=2{ExclusionOption(exclusionListPath)}");
                if (!string.IsNullOrWhiteSpace(siteStrategy))
                    rules[^1] = StrategyCatalog.Compose(rules[^1], siteStrategy, normalizedLevel);
            }
        }

        if (includeYouTubeWeb)
        {
            const string youtubeImageDomains = "ggpht.com,ytimg.com,googleusercontent.com,gstatic.com,cloudflare-ech.com";
            const string youtubeVideoDomains = "googlevideo.com,video.google.com,redirector.googlevideo.com";
            var includeYoutubeQuic = normalizedYoutubeTransport != "http2";
            var youtubeTcpStrategy = mobileCompatibilityMode ? MobileYoutubeTcpStrategy(youtubeMobileStrategy) : YoutubeFastTcpStrategy();

            rules.Add($"--filter-tcp=443 --hostlist-domains={youtubeImageDomains} {ContentTcpStrategy()}{ExclusionOption(exclusionListPath)}");
            if (includeYoutubeQuic)
                rules.Add($"--filter-udp=443 --hostlist-domains={youtubeImageDomains} {YoutubeQuicStrategy(mobileCompatibilityMode)}{ExclusionOption(exclusionListPath)}");

            rules.Add($"--filter-tcp=443 --hostlist-domains={youtubeVideoDomains} {youtubeTcpStrategy}{ExclusionOption(exclusionListPath)}");
            if (includeYoutubeQuic)
                rules.Add($"--filter-udp=443 --hostlist-domains={youtubeVideoDomains} {YoutubeQuicStrategy(mobileCompatibilityMode)}{ExclusionOption(exclusionListPath)}");

            AddDomainRules(rules, "files\\list-youtube.txt", normalizedLevel, baseTuning,
                includeHttp: true, includeQuic: includeYoutubeQuic,
                mobileCompatibilityMode ? 2 : FastQuicRepeats(baseTuning), exclusionListPath, youtubeTcpStrategy);

            rules.Add($"--filter-tcp=443 --ipset={QuoteWinwsPath("files\\list-youtube-ipset.txt")} {youtubeTcpStrategy}{ExclusionOption(exclusionListPath)}");
            if (includeYoutubeQuic)
                rules.Add($"--filter-udp=443 --ipset={QuoteWinwsPath("files\\list-youtube-ipset.txt")} {YoutubeQuicStrategy(mobileCompatibilityMode)}{ExclusionOption(exclusionListPath)}");
        }

        if (includeDiscordWeb)
        {
            if (advisorStrategy?.Discord == "flowseal-alt9")
            {
                rules.Add($"--filter-tcp=443 --hostlist-domains=stable.dl2.discordapp.net {FlowsealTcpBlock("flowseal-alt9", normalizedLevel, google: true)}{ExclusionOption(exclusionListPath)}");
            }

            if (advisorStrategy?.Discord is "discord-startup" or "discord-startup-media")
            {
                rules.Add($"--filter-tcp=443 --hostlist-domains=discord.com,updates.discord.com,stable.dl2.discordapp.net,gateway.discord.gg --payload=tls_client_hello --out-range=-n3 --lua-desync=multisplit:pos=1,midsld{ExclusionOption(exclusionListPath)}");
            }

            const string discordCdnDomains = "cdn.discordapp.com,media.discordapp.net,images-ext-1.discordapp.net,images-ext-2.discordapp.net";
            var discordCdnStrategy = mobileCompatibilityMode
                ? MobileDiscordTcpStrategy(discordMobileStrategy)
                : TcpStrategy("moderate", 0, "681", "google");
            rules.Add($"--filter-tcp=443 --hostlist-domains={discordCdnDomains} {discordCdnStrategy}{ExclusionOption(exclusionListPath)}");
            rules.Add($"--filter-udp=443 --hostlist-domains={discordCdnDomains} {QuicFakeRule(2)}{ExclusionOption(exclusionListPath)}");

            if (mobileCompatibilityMode)
            {
                var discordHostlist = QuoteWinwsPath("files\\list-discord.txt");
                var excl = ExclusionOption(exclusionListPath);
                rules.Add($"--filter-tcp=80 --hostlist={discordHostlist} {HttpSplitStrategy()}{excl}");
                rules.Add($"--filter-tcp=443 --hostlist={discordHostlist} {MobileDiscordTcpStrategy(discordMobileStrategy)}{excl}");
                rules.Add($"--filter-udp=443 --hostlist={discordHostlist} {QuicFakeRule(2)}{excl}");
            }
            else
            {
                AddDomainRules(rules, "files\\list-discord.txt", normalizedLevel, tuning, includeHttp: true, includeQuic: true,
                    StableQuicRepeats(normalizedLevel, tuning), exclusionListPath);
            }
        }

        if (includeTelegramWeb || includeTelegramDesktop)
        {
            AddTelegramDomainRules(rules, includeTelegramWeb, exclusionListPath, mobileCompatibilityMode, telegramStrategy, normalizedLevel);
            if (!mobileCompatibilityMode)
            {
                var telegramPorts = includeTelegramDesktop ? "443,5222" : "443";
                var ipsetOption = $"--ipset={QuoteWinwsPath("files\\list-telegram-ipset.txt")}";
                rules.Add($"--filter-tcp={telegramPorts} {ipsetOption} {TelegramIpStrategy()}{ExclusionOption(exclusionListPath)}");
            }
        }

        if (includeRoblox)
        {
            rules.Add($"--filter-tcp=443 --hostlist-domains=rbxcdn.com {ContentTcpStrategy()}{ExclusionOption(exclusionListPath)}");
            rules.Add($"--filter-tcp=443 --hostlist-domains=thumbnails.roblox.com {ContentTcpStrategy()}{ExclusionOption(exclusionListPath)}");
            rules.Add($"--filter-udp=443 --hostlist-domains=rbxcdn.com {QuicFakeRule(mobileCompatibilityMode ? 2 : 3)}{ExclusionOption(exclusionListPath)}");
            AddDomainRules(rules, "files\\list-roblox.txt", mobileCompatibilityMode ? "moderate" : normalizedLevel,
                mobileCompatibilityMode ? 0 : baseTuning, includeHttp: true, includeQuic: true,
                mobileCompatibilityMode ? 2 : StableQuicRepeats(normalizedLevel, baseTuning), exclusionListPath);
        }

        if (includePhasmophobia)
        {
            AddDomainRules(rules, "files\\list-phasmophobia.txt", normalizedLevel, baseTuning,
                includeHttp: true, includeQuic: true, StableQuicRepeats(normalizedLevel, baseTuning), exclusionListPath);
        }

        if (includeDeadByDaylight)
        {
            AddDomainRules(rules, "files\\list-deadbydaylight.txt", mobileCompatibilityMode ? "moderate" : normalizedLevel,
                mobileCompatibilityMode ? 0 : baseTuning, includeHttp: true, includeQuic: true,
                mobileCompatibilityMode ? 2 : StableQuicRepeats(normalizedLevel, baseTuning), exclusionListPath);
        }

        if (!string.IsNullOrWhiteSpace(customBypassListPath))
        {
            AddDomainRules(rules, customBypassListPath, normalizedLevel, baseTuning,
                includeHttp: true, includeQuic: true, StableQuicRepeats(normalizedLevel, baseTuning), exclusionListPath);
        }

        if (includeDiscordVoice)
        {
            var voiceRepeats = mobileCompatibilityMode ? 2 : VoiceRepeats(baseTuning);
            rules.Add($"--filter-udp=19294-19344,50000-50100 --filter-l7=discord,stun --payload=discord_ip_discovery,stun --out-range=-d2 --lua-desync=fake:blob=fake_discord_udp:repeats={voiceRepeats}");
            rules.Add($"--filter-tcp=2053,2083,2087,2096,8443 --hostlist-domains=discord.media {TcpStrategy(mobileCompatibilityMode ? "moderate" : normalizedLevel, mobileCompatibilityMode ? 0 : baseTuning, "681", "google")}{ExclusionOption(exclusionListPath)}");
        }

        if (includePhasmophobia && (!mobileCompatibilityMode || advisorStrategy?.RouteTemplate == "narrow"))
        {
            rules.Add($"--filter-udp={PhasmophobiaVoiceUdpPorts} --payload=unknown --out-range=-d2 --lua-desync=fake:blob=fake_game_udp:repeats=2");
        }

        if (advisorStrategy is not null)
        {
            for (var i = 0; i < rules.Count; i++)
                rules[i] = ComposeAdvisorRule(rules[i], advisorStrategy);
        }

        var tcpFilter = string.Join(',', tcpPorts);
        var command = AssembleCommand(tcpFilter, udpFilter, rules, luaRootDirectory: null, forceTcpIn: true);
        if (command.Length > 28000)
            throw new ArgumentException("Слишком много правил для одной команды winws2. Сократите число доменов и портов.");
        Winws2CommandValidator.ValidateOrThrow(command, binDirectory: null, checkFilesExist: false);
        return command;
    }

    public static string ComposeYoutubeOnly(string original, AdvisorStrategySpec baseline, AdvisorStrategySpec candidate)
    {
        YoutubeOnlyPolicy.Validate(baseline, candidate);
        if (candidate == baseline) return original;

        var rawSections = original.Split(" --new", StringSplitOptions.None);
        var indexes = Enumerable.Range(0, rawSections.Length).Where(i => WinwsProfileComposer.IsYoutubeRule(rawSections[i])).ToArray();
        if (indexes.Length == 0) throw new ArgumentException("В текущей команде нет блока YouTube");

        var composed = Compose(new() { YouTube = true }, candidate.Level, new(), null, null, candidate.Tuning,
            youtubeTransport: candidate.YouTubeTransport, advisorStrategy: candidate);
        var (_, candidateRules) = SplitGlobalPrefixAndRules(composed);
        var selected = candidateRules
            .Where(WinwsProfileComposer.IsYoutubeRule)
            .Where(r => candidate.YouTubeTransport != "http2" || !r.Contains("--filter-udp=", StringComparison.Ordinal))
            .OrderBy(r => r.Contains("--ipset=", StringComparison.Ordinal) ? 1 : 0)
            .Select(r => " " + r)
            .ToArray();

        if (selected.Length != indexes.Length)
            throw new ArgumentException("Изменение транспортного охвата требует отдельного набора правил; этот подбор сохраняет QUIC-охват");

        for (var i = 0; i < indexes.Length; i++)
        {
            if (indexes[i] == 0)
            {
                var (prefix, _) = SplitGlobalPrefixAndRules(rawSections[0]);
                rawSections[0] = string.IsNullOrWhiteSpace(prefix) ? selected[i].TrimStart() : prefix + selected[i];
            }
            else
            {
                rawSections[indexes[i]] = selected[i];
            }
        }

        var result = string.Join(" --new", rawSections);
        if (result.Length > 28000)
            throw new ArgumentException("Команда YouTube превышает безопасный предел длины winws2");
        YoutubeOnlyPolicy.AssertIsolated(original, result);
        Winws2CommandValidator.ValidateOrThrow(result, binDirectory: null, checkFilesExist: false);
        return result;
    }

    public static string ApplyRobloxTcpBlock(string command, string block, string level)
    {
        if (string.IsNullOrWhiteSpace(command)) throw new ArgumentException("Пустая команда winws2 для Roblox.");
        var isCatalogId = Winws2StrategyCatalog.IsCatalogId(block);
        if (!isCatalogId && (block is not ("baseline" or "minimal" or "split" or "disorder") || !AdvisorStrategyPolicy.Blocks(level).Contains(block)))
            throw new ArgumentException("Недопустимый блок Roblox");
        if (block == "baseline") return command;

        var spec = new AdvisorStrategySpec { EngineVersion = (int)EngineKind.WinwsV2, Level = level, Roblox = block };
        var rawSections = command.Split(" --new", StringSplitOptions.None);
        for (var i = 0; i < rawSections.Length; i++)
        {
            var r = rawSections[i];
            if (r.Contains("--filter-tcp=", StringComparison.Ordinal) &&
                (r.Contains("list-roblox.txt", StringComparison.Ordinal) ||
                 r.Contains("--hostlist-domains=rbxcdn.com", StringComparison.Ordinal) ||
                 r.Contains("--hostlist-domains=thumbnails.roblox.com", StringComparison.Ordinal)))
            {
                if (i == 0)
                {
                    var (prefix, firstRules) = SplitGlobalPrefixAndRules(r);
                    if (firstRules.Count > 0)
                    {
                        var updatedRule = ComposeAdvisorRule(firstRules[0], spec);
                        rawSections[i] = string.IsNullOrWhiteSpace(prefix) ? updatedRule : prefix + " " + updatedRule;
                    }
                }
                else
                {
                    rawSections[i] = (r.StartsWith(' ') ? " " : string.Empty) + ComposeAdvisorRule(r.Trim(), spec);
                }
            }
        }

        var updated = string.Join(" --new", rawSections);
        Winws2CommandValidator.ValidateOrThrow(updated, binDirectory: null, checkFilesExist: false);
        return updated;
    }

    public static string FlowsealTcpBlock(string block, string level, bool google = false)
    {
        if (Winws2StrategyCatalog.IsCatalogId(block))
        {
            var entry = Winws2StrategyCatalog.Require(block, level);
            return Winws2StrategyCatalog.RenderTcpDesync(entry.Atomic, https: true, level);
        }

        if (!AdvisorStrategyPolicy.Blocks(level).Contains(block))
            throw new ArgumentException("Блок недоступен для выбранного уровня.");

        var overlap = Math.Min(block == "flowseal-alt2" ? 652 : block == "flowseal-general" && !google ? 568 : 681,
            AdvisorStrategyPolicy.MaxOverlap(level));
        var blob = google ? "fake_tls_google" : "fake_tls_4pda";
        var sni = google ? "www.google.com" : "4pda.to";
        var repeats = Math.Min(6, AdvisorStrategyPolicy.MaxTcpRepeats(level));

        var hostfakeRepeats = Math.Min(4, AdvisorStrategyPolicy.MaxTcpRepeats(level));
        return block switch
        {
            "flowseal-alt9" =>
                $"--payload=tls_client_hello --out-range=-n3 --lua-desync=hostfakesplit:host={(google ? "www.google.com" : "ozon.ru")}:midhost=midsld:repeats={hostfakeRepeats}:{(google ? "tcp_ts=-1000:ip_id=zero" : "tcp_ts=-1000:tcp_md5")}",
            "flowseal-general" =>
                $"--payload=tls_client_hello --out-range=-n3 --lua-desync=multisplit:pos=1,midsld:seqovl={overlap}:seqovl_pattern={blob}{(google ? ":ip_id=zero" : "")}",
            "flowseal-alt2" =>
                $"--payload=tls_client_hello --out-range=-n3 --lua-desync=multisplit:pos=2:seqovl={overlap}:seqovl_pattern={blob}{(google ? ":ip_id=zero" : "")}",
            "flowseal-fake-tls" =>
                $"--payload=tls_client_hello --out-range=-n3 --lua-desync=fake:blob={blob}:repeats={repeats}:tcp_ack=-66000:tcp_ts_up:tls_mod=rnd,dupsid,sni={sni}{(google ? ":ip_id=zero" : "")} --lua-desync=multisplit:pos=1,midsld:seqovl={overlap}:seqovl_pattern={blob}",
            _ => throw new ArgumentException("Неизвестный preset winws2")
        };
    }

    public static string ComposeAdvisorRule(string rule, AdvisorStrategySpec spec)
    {
        if (WinwsProfileComposer.IsYoutubeRule(rule) && spec.YouTubeParameters is { } yp)
        {
            if (yp.Winws2 is { } atomic)
            {
                return rule.Contains("--filter-tcp=", StringComparison.Ordinal)
                    ? $"{Winws2StrategyCatalog.StripDesyncFromRule(rule)} {Winws2StrategyCatalog.RenderTcpDesync(atomic, rule.Contains("--filter-tcp=443", StringComparison.Ordinal), spec.Level)}".Trim()
                    : $"{Winws2StrategyCatalog.StripL7FromRule(Winws2StrategyCatalog.StripDesyncFromRule(rule))} {Winws2StrategyCatalog.RenderQuicDesync(atomic, spec.Level)}".Trim();
            }

            var mapped = ConvertLegacyYoutubeParameters(yp, spec.Level);
            return rule.Contains("--filter-tcp=", StringComparison.Ordinal)
                ? $"{Winws2StrategyCatalog.StripDesyncFromRule(rule)} {Winws2StrategyCatalog.RenderTcpDesync(mapped, rule.Contains("--filter-tcp=443", StringComparison.Ordinal), spec.Level)}".Trim()
                : $"{Winws2StrategyCatalog.StripL7FromRule(Winws2StrategyCatalog.StripDesyncFromRule(rule))} {Winws2StrategyCatalog.RenderQuicDesync(mapped, spec.Level)}".Trim();
        }

        var block = "baseline";
        if (WinwsProfileComposer.IsYoutubeRule(rule)) block = spec.YouTube;
        else if (rule.Contains("list-discord.txt", StringComparison.Ordinal) || rule.Contains("--hostlist-domains=cdn.discordapp.com", StringComparison.Ordinal)) block = spec.Discord;
        else if (rule.Contains("list-telegram.txt", StringComparison.Ordinal) || rule.Contains("--hostlist-domains=kws.web.telegram.org", StringComparison.Ordinal)) block = spec.Telegram;
        else if ((rule.Contains("list-roblox.txt", StringComparison.Ordinal) || rule.Contains("--hostlist-domains=rbxcdn.com", StringComparison.Ordinal) || rule.Contains("--hostlist-domains=thumbnails.roblox.com", StringComparison.Ordinal)) &&
                 rule.Contains("--filter-tcp=", StringComparison.Ordinal)) block = spec.Roblox;
        else if (rule.Contains("--hostlist-domains=", StringComparison.Ordinal) && spec.SiteStrategies is { } siteMap)
        {
            foreach (var pair in siteMap)
            {
                if (rule.Contains(pair.Key, StringComparison.OrdinalIgnoreCase))
                {
                    block = pair.Value;
                    break;
                }
            }
        }

        if (block == "discord-startup") return rule;
        if (block is "discord-media" or "discord-startup-media")
        {
            if (!rule.Contains("--filter-tcp=443 --hostlist-domains=cdn.discordapp.com", StringComparison.Ordinal)) return rule;
            block = "disorder";
        }
        if (block == "baseline")
            return ApplyAdvisorBoundsAndOverrides(rule, spec, block);
        if (block == "direct")
            return $"{Winws2StrategyCatalog.StripDesyncFromRule(rule)} --lua-desync=pass".Trim();

        if (Winws2StrategyCatalog.IsCatalogId(block))
            return Winws2StrategyCatalog.ComposeCatalogRule(rule, block, spec.Level);

        if (StrategyCatalog.IsCatalog(block) && StrategyCatalog.FindV1(block) is { } legacyCatalogEntry)
        {
            var mappedAtomic = ConvertLegacyCatalogEntry(legacyCatalogEntry, spec.Level);
            if (rule.Contains("--filter-udp=", StringComparison.Ordinal))
                return $"{Winws2StrategyCatalog.StripL7FromRule(Winws2StrategyCatalog.StripDesyncFromRule(rule))} {Winws2StrategyCatalog.RenderQuicDesync(mappedAtomic, spec.Level)}".Trim();
            var legacyHttps = !rule.Contains("--filter-tcp=80 ", StringComparison.Ordinal);
            return $"{Winws2StrategyCatalog.StripDesyncFromRule(rule)} {Winws2StrategyCatalog.RenderTcpDesync(mappedAtomic, legacyHttps, spec.Level)}".Trim();
        }

        if (rule.Contains("--filter-udp=", StringComparison.Ordinal))
            return rule;

        var isHttps = !rule.Contains("--filter-tcp=80 ", StringComparison.Ordinal);
        if (!isHttps)
            return $"{Winws2StrategyCatalog.StripDesyncFromRule(rule)} {HttpSplitStrategy()}".Trim();

        var isRobloxRule = rule.Contains("list-roblox.txt", StringComparison.Ordinal) ||
                           rule.Contains("rbxcdn.com", StringComparison.Ordinal) ||
                           rule.Contains("thumbnails.roblox.com", StringComparison.Ordinal);
        var isTelegramRule = rule.Contains("telegram", StringComparison.Ordinal);
        var isYoutubeRule = WinwsProfileComposer.IsYoutubeRule(rule);

        var patternKey = isTelegramRule ? "max" : "google";
        var desync = block switch
        {
            "minimal" when isRobloxRule => ContentTcpStrategy(),
            "minimal" => TcpStrategy("light", 0, "681", patternKey),
            "split" when isRobloxRule => "--payload=tls_client_hello --out-range=-n3 --lua-desync=multisplit:pos=midsld",
            "split" => TcpStrategy("moderate", 0, "681", patternKey),
            "disorder" when isRobloxRule =>
                "--payload=tls_client_hello --out-range=-n3 --lua-desync=fake:blob=fake_tls_google:repeats=2:tcp_ack=-66000:tcp_ts_up:tls_mod=rnd,dupsid,sni=www.google.com --lua-desync=multidisorder:pos=1,midsld",
            "disorder" => isTelegramRule ? TelegramWebTcpStrategy() : YoutubeFastTcpStrategy(),
            "youtube-segment" => "--payload=tls_client_hello --out-range=-n3 --lua-desync=multisplit:pos=1,midsld",
            "youtube-tls" =>
                $"--payload=tls_client_hello --out-range=-n3 --lua-desync=fake:blob=fake_tls_google:repeats={Math.Min(6, AdvisorStrategyPolicy.MaxTcpRepeats(spec.Level))}:tcp_ack=-66000:tcp_ts_up:tls_mod=rnd,dupsid,sni=www.google.com --lua-desync=multidisorder:pos=1,midsld",
            "youtube-hostfake" =>
                $"--payload=tls_client_hello --out-range=-n3 --lua-desync=hostfakesplit:host=www.google.com:midhost=midsld:repeats={Math.Min(2, AdvisorStrategyPolicy.MaxTcpRepeats(spec.Level))}:tcp_ts=-1000:ip_id=zero",
            "flowseal-alt9" or "flowseal-general" or "flowseal-alt2" or "flowseal-fake-tls" =>
                FlowsealTcpBlock(block, spec.Level, isYoutubeRule),
            _ => throw new ArgumentException($"Неизвестный блок стратегии winws2: {block}")
        };

        var updatedRule = block == "baseline" ? rule : $"{Winws2StrategyCatalog.StripDesyncFromRule(rule)} {desync}".Trim();
        return ApplyAdvisorBoundsAndOverrides(updatedRule, spec, block);
    }

    private static string ApplyAdvisorBoundsAndOverrides(string rule, AdvisorStrategySpec spec, string block)
    {
        if (spec.RouteTemplate == "inherit" && !spec.Experimental &&
            !(block != "baseline" && (rule.Contains("roblox", StringComparison.Ordinal) || rule.Contains("rbxcdn", StringComparison.Ordinal))))
            return rule;

        var isRobloxRule = rule.Contains("list-roblox", StringComparison.Ordinal) ||
                           rule.Contains("rbxcdn", StringComparison.Ordinal) ||
                           rule.Contains("thumbnails.roblox.com", StringComparison.Ordinal);
        var isProtectedFixedRule = rule.Contains("list-doh", StringComparison.Ordinal) ||
                                   rule.Contains("fake_discord_udp", StringComparison.Ordinal) ||
                                   rule.Contains("fake_game_udp", StringComparison.Ordinal) ||
                                   isRobloxRule && block == "baseline" ||
                                   rule.Contains("deadbydaylight", StringComparison.Ordinal) ||
                                   rule.Contains("list-phasmophobia", StringComparison.Ordinal) ||
                                   rule.Contains("list-telegram-ipset", StringComparison.Ordinal) ||
                                   rule.Contains("--hostlist-domains=discord.media", StringComparison.Ordinal);
        if (isProtectedFixedRule)
            return rule;

        var isTcp = rule.Contains("--filter-tcp=", StringComparison.Ordinal);
        var maxTcp = AdvisorStrategyPolicy.MaxTcpRepeats(spec.Level);
        var maxOvl = AdvisorStrategyPolicy.MaxOverlap(spec.Level);

        rule = Regex.Replace(rule, @"repeats=(\d+)", m =>
            $"repeats={Math.Min(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), isTcp ? maxTcp : 4)}");
        rule = Regex.Replace(rule, @"seqovl=(\d+)", m =>
            $"seqovl={Math.Min(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), maxOvl)}");

        if (isTcp && spec.TcpRepeats is { } tcpRep)
            rule = Regex.Replace(rule, @"repeats=\d+", $"repeats={Math.Min(tcpRep, maxTcp)}");
        if (!isTcp && spec.QuicRepeats is { } quicRep && rule.Contains("--filter-l7=quic", StringComparison.Ordinal))
            rule = Regex.Replace(rule, @"repeats=\d+", $"repeats={Math.Clamp(quicRep, 1, 6)}");
        if (isTcp && spec.Overlap is { } ovl)
            rule = Regex.Replace(rule, @"seqovl=\d+", $"seqovl={Math.Min(ovl, maxOvl)}");

        return rule;
    }

    public static string QuoteWinwsPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "\"\"";

        var requiresQuotes = path.Any(ch => char.IsWhiteSpace(ch) || ch > 0x7F || ch is '"' or '&' or '(' or ')' or ',' or ';' or '\'');
        if (!requiresQuotes)
            return path;

        return "\"" + EscapeQuotedInterior(path) + "\"";
    }

    public static string FormatLuaInitArg(string luaFilePath)
    {
        if (string.IsNullOrWhiteSpace(luaFilePath))
            throw new ArgumentException("Путь Lua-скрипта не может быть пустым.", nameof(luaFilePath));
        return $"--lua-init=@\"{EscapeQuotedInterior(luaFilePath)}\"";
    }

    public static string FormatReadableArguments(string command, int maxLength = 2000)
    {
        if (string.IsNullOrWhiteSpace(command)) return string.Empty;
        var formatted = command.Replace(" --new ", " \\\n  --new ", StringComparison.Ordinal);
        return formatted.Length <= maxLength ? formatted : formatted[..maxLength] + $" ... (+{formatted.Length - maxLength} chars)";
    }

    public static Winws2AtomicParams ConvertLegacyYoutubeParameters(YoutubeParameters yp, string level)
    {
        var desync = yp.TcpTechnique switch
        {
            "disorder" => "multidisorder",
            "fakeSplit" => "fake+multisplit",
            "fakeDisorder" => "fake+multidisorder",
            "hostFake" => "hostfakesplit",
            _ => "multisplit"
        };

        var pos = yp.SplitPattern switch
        {
            "firstByte" or "first" => "1",
            "sni" or "midsld" => "midsld",
            "firstSniAndHost" => "1,midsld,host",
            _ => "1,midsld"
        };

        var (blob, sni) = yp.TemplateId switch
        {
            "max" => ("fake_tls_max", "max.ru"),
            "4pda" => ("fake_tls_4pda", "4pda.to"),
            _ => ("fake_tls_google", "www.google.com")
        };

        var usesFake = desync.Contains("fake", StringComparison.Ordinal) || desync == "hostfakesplit";
        var raw = new Winws2AtomicParams(
            Desync: desync,
            Pos: pos,
            Blob: blob,
            TlsMod: usesFake ? $"rnd,dupsid,sni={sni}" : "none",
            Fooling: usesFake ? "tcp_ack=-66000:tcp_ts_up" : "none",
            Ttl: "none",
            Repeats: usesFake ? Math.Max(1, yp.FakeRepeats) : 0,
            Cutoff: "-n3",
            QuicRepeats: Math.Clamp(yp.QuicRepeats, 1, 6),
            QuicBlob: "fake_quic_google",
            QuicCutoff: "-d2",
            QuicMode: "fake");
        return Winws2StrategyCatalog.NormalizeAtomicParams(raw, level);
    }

    public static Winws2AtomicParams ConvertLegacyCatalogEntry(StrategyCatalogEntry entry, string level)
    {
        var desync = entry.Family switch
        {
            "disorder" => "multidisorder",
            "fake-split" => "fake+multisplit",
            "fake-disorder" => "fake+multidisorder",
            _ => "multisplit"
        };
        var (blob, sni) = entry.Template.Id switch
        {
            "max" => ("fake_tls_max", "max.ru"),
            "4pda" => ("fake_tls_4pda", "4pda.to"),
            _ => ("fake_tls_google", "www.google.com")
        };
        var usesFake = desync.Contains("fake", StringComparison.Ordinal);
        return Winws2StrategyCatalog.NormalizeAtomicParams(new Winws2AtomicParams(
            Desync: desync,
            Pos: entry.Split,
            Blob: blob,
            TlsMod: usesFake ? $"rnd,dupsid,sni={sni}" : "none",
            Fooling: usesFake ? "tcp_ack=-66000:tcp_ts_up" : "none",
            Ttl: "none",
            Repeats: usesFake ? Math.Max(1, entry.Repeats) : 0,
            Cutoff: "-n3",
            QuicRepeats: entry.QuicRepeats,
            QuicBlob: "fake_quic_google",
            QuicCutoff: "-d2",
            QuicMode: "fake"), level);
    }

    public static (string GlobalPrefix, List<string> Rules) SplitGlobalPrefixAndRules(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return (string.Empty, []);

        var tokens = Winws2CommandValidator.Tokenize(command);
        var globalTokens = new List<string>();
        var sections = new List<List<string>>();
        var inSection = false;
        var current = new List<string>();

        foreach (var token in tokens)
        {
            if (token == "--new" || token.StartsWith("--new=", StringComparison.Ordinal))
            {
                if (current.Count > 0)
                {
                    sections.Add(current);
                    current = [];
                }
                inSection = true;
                continue;
            }

            if (!inSection && (token.StartsWith("--wf-", StringComparison.Ordinal) ||
                               token.StartsWith("--lua-init=", StringComparison.Ordinal) ||
                               token.StartsWith("--blob=", StringComparison.Ordinal) ||
                               token == "--dry-run"))
            {
                globalTokens.Add(ReQuoteToken(token));
            }
            else
            {
                inSection = true;
                current.Add(ReQuoteToken(token));
            }
        }

        if (current.Count > 0)
            sections.Add(current);

        return (string.Join(' ', globalTokens), sections.Select(s => string.Join(' ', s)).ToList());
    }

    private static string AssembleCommand(string tcpPortsFilter, string udpPortsFilter, IReadOnlyList<string> rules, string? luaRootDirectory, bool forceTcpIn = false)
    {
        var globalParts = new List<string>
        {
            "--wf-dup-check=1",
            $"--wf-tcp-out={tcpPortsFilter}",
            $"--wf-udp-out={udpPortsFilter}"
        };

        var joinedRules = string.Join(" --new ", rules);
        if (forceTcpIn || RequiresIncomingTcpCapture(joinedRules))
            globalParts.Add($"--wf-tcp-in={tcpPortsFilter}");

        foreach (var rel in LuaInitRelativePaths)
        {
            var path = string.IsNullOrWhiteSpace(luaRootDirectory) ? rel : Path.Combine(luaRootDirectory, rel);
            globalParts.Add(FormatLuaInitArg(path));
        }

        return string.Join(' ', globalParts) + " " + joinedRules;
    }

    private static bool RequiresIncomingTcpCapture(string command) =>
        command.Contains("ip_autottl=", StringComparison.Ordinal) ||
        command.Contains("ip6_autottl=", StringComparison.Ordinal) ||
        command.Contains("--lua-desync=wssize", StringComparison.Ordinal) ||
        command.Contains("--lua-desync=synack", StringComparison.Ordinal) ||
        command.Contains("--lua-desync=circular", StringComparison.Ordinal);

    private static void AddDomainRules(
        List<string> rules,
        string hostlist,
        string level,
        int tuning,
        bool includeHttp,
        bool includeQuic,
        int quicRepeats,
        string? exclusionListPath,
        string? customHttpsStrategy = null)
    {
        var hostlistOption = $"--hostlist={QuoteWinwsPath(hostlist)}";
        var excl = ExclusionOption(exclusionListPath);

        if (includeHttp)
            rules.Add($"--filter-tcp=80 {hostlistOption} {HttpSplitStrategy()}{excl}");

        var httpsStrategy = customHttpsStrategy ?? TcpStrategy(level, tuning, "681", "google");
        rules.Add($"--filter-tcp=443 {hostlistOption} {httpsStrategy}{excl}");

        if (includeQuic)
            rules.Add($"--filter-udp=443 {hostlistOption} {QuicFakeRule(quicRepeats)}{excl}");
    }

    private static void AddTelegramDomainRules(
        List<string> rules,
        bool includeQuic,
        string? exclusionListPath,
        bool mobileCompatibilityMode,
        string telegramStrategy,
        string level)
    {
        var websocketDomains = "kws.web.telegram.org,zws.web.telegram.org," + string.Join(',', TelegramEndpointRegistry.TransportHosts);
        var excl = ExclusionOption(exclusionListPath);

        if (mobileCompatibilityMode)
            rules.Add($"--filter-tcp=443 --hostlist-domains={websocketDomains} {MobileTelegramWebSocketStrategy(level)}{excl}");

        var tlsStrategy = mobileCompatibilityMode
            ? WinwsProfileComposer.NormalizeTelegramStrategy(telegramStrategy) == "balanced"
                ? TcpStrategy("moderate", 0, "681", "max")
                : TelegramWebTcpStrategy()
            : TelegramWebTcpStrategy();

        rules.Add($"--filter-tcp=443 --hostlist={QuoteWinwsPath("files\\list-telegram.txt")} --hostlist-domains={websocketDomains} {tlsStrategy}{excl}");

        if (includeQuic)
            rules.Add($"--filter-udp=443 --hostlist={QuoteWinwsPath("files\\list-telegram.txt")} {QuicFakeRule(3)}{excl}");
    }

    private static string HttpSplitStrategy() =>
        "--payload=http_req --out-range=-n3 --lua-desync=multisplit:pos=method+2";

    private static string ContentTcpStrategy() =>
        "--payload=tls_client_hello --out-range=-n3 --lua-desync=multisplit:pos=1,midsld";

    private static string YoutubeFastTcpStrategy() =>
        "--payload=tls_client_hello --out-range=-n3 " +
        "--lua-desync=fake:blob=fake_tls_google:repeats=2:tcp_ack=-66000:tcp_ts_up:tls_mod=rnd,dupsid,sni=www.google.com:ip_id=zero " +
        "--lua-desync=multisplit:pos=1,midsld:seqovl=681:seqovl_pattern=fake_tls_google:ip_id=zero";

    private static string TelegramWebTcpStrategy() =>
        "--payload=tls_client_hello --out-range=-n3 " +
        "--lua-desync=fake:blob=fake_tls_max:repeats=6:tcp_ack=-66000:tcp_ts_up:tls_mod=rnd,dupsid,sni=max.ru " +
        "--lua-desync=multidisorder:pos=1,midsld:seqovl=681:seqovl_pattern=fake_tls_max";

    private static string TelegramIpStrategy() =>
        "--payload=empty --out-range=<s1 --lua-desync=syndata:blob=fake_tls_max:tcp_ts=-1000 " +
        "--payload=tls_client_hello --out-range=-n3 " +
        "--lua-desync=fake:blob=fake_tls_max:repeats=6:tcp_ts=-1000 " +
        "--lua-desync=fakeddisorder:pos=1:pattern=0x00:repeats=6:tcp_ts=-1000";

    private static string MobileTelegramWebSocketStrategy(string level) => WinwsProfileComposer.NormalizeLevel(level) switch
    {
        "light" => TcpStrategy("light", 0, "681", "max"),
        "moderate" => "--payload=tls_client_hello --out-range=-n3 --lua-desync=multisplit:pos=1,midsld:seqovl=681:seqovl_pattern=fake_tls_max",
        _ => TelegramWebTcpStrategy()
    };

    private static string MobileDiscordTcpStrategy(string strategy) => WinwsProfileComposer.NormalizeMobileServiceStrategy(strategy) switch
    {
        "fallback" =>
            "--payload=tls_client_hello --out-range=-n3 " +
            "--lua-desync=fake:blob=fake_tls_google:repeats=6:tcp_ack=-66000:tcp_ts_up:tls_mod=rnd,dupsid,sni=www.google.com " +
            "--lua-desync=multidisorder:pos=1,midsld:seqovl=681:seqovl_pattern=fake_tls_google",
        _ => YoutubeFastTcpStrategy()
    };

    private static string MobileYoutubeTcpStrategy(string strategy) => WinwsProfileComposer.NormalizeMobileServiceStrategy(strategy) switch
    {
        "fallback" => TcpStrategy("moderate", 0, "681", "google"),
        _ => YoutubeFastTcpStrategy()
    };

    private static string TcpStrategy(string level, int tuning, string overlap, string templateKey)
    {
        var normLevel = WinwsProfileComposer.NormalizeLevel(level);
        var normTuning = WinwsProfileComposer.NormalizeTuning(tuning);
        var baseOverlap = int.TryParse(overlap, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 681;
        var adjOverlap = Math.Min(baseOverlap + normTuning * 64, AdvisorStrategyPolicy.MaxOverlap(normLevel));
        var repeats = Math.Min(normLevel switch
        {
            "light" => 2,
            "moderate" => 4,
            "medium" => 6,
            "complex" => 8,
            "aggressive" => 12,
            _ => 6
        } + normTuning * 2, 18);
        var (blob, sni) = templateKey switch
        {
            "max" => ("fake_tls_max", "max.ru"),
            "4pda" => ("fake_tls_4pda", "4pda.to"),
            _ => ("fake_tls_google", "www.google.com")
        };

        return normLevel switch
        {
            "light" =>
                $"--payload=tls_client_hello --out-range=-n3 --lua-desync=fake:blob={blob}:repeats={Math.Min(repeats, AdvisorStrategyPolicy.MaxTcpRepeats("light"))}:ip_autottl=-2,3-20:tls_mod=rnd,dupsid,sni={sni}",
            "moderate" =>
                $"--payload=tls_client_hello --out-range=-n3 --lua-desync=fake:blob={blob}:repeats={repeats}:tcp_ts=-1000:tls_mod=rnd,dupsid,sni={sni} --lua-desync=fakedsplit:pos=1:pattern=0x00:repeats={repeats}:tcp_ts=-1000",
            "medium" =>
                $"--payload=tls_client_hello --out-range=-n3 --lua-desync=multisplit:pos=1:seqovl={adjOverlap}:seqovl_pattern={blob}",
            _ =>
                $"--payload=tls_client_hello --out-range=-n3 --lua-desync=fake:blob={blob}:repeats={repeats}:tcp_ts=-1000:tls_mod=rnd,dupsid,sni={sni} --lua-desync=fakedsplit:pos=1:pattern=0x00:repeats={repeats}:tcp_ts=-1000"
        };
    }

    private static string YoutubeQuicStrategy(bool mobile) =>
        QuicFakeRule(mobile ? 2 : 6);

    private static string QuicFakeRule(int repeats) =>
        $"--filter-l7=quic --payload=quic_initial --out-range=-d2 --lua-desync=fake:blob=fake_quic_google:repeats={Math.Clamp(repeats, 1, 8)}";

    private static int FastQuicRepeats(int tuning) => Math.Clamp(2 + WinwsProfileComposer.NormalizeTuning(tuning), 2, 4);

    private static int StableQuicRepeats(string level, int tuning)
    {
        var baseRepeats = WinwsProfileComposer.NormalizeLevel(level) switch
        {
            "light" => 2,
            "moderate" => 4,
            "medium" => 6,
            "complex" => 8,
            "aggressive" => 12,
            _ => 6
        };
        return Math.Clamp(baseRepeats + WinwsProfileComposer.NormalizeTuning(tuning) * 2, 2, 8);
    }

    private static int VoiceRepeats(int tuning) => Math.Clamp(2 + WinwsProfileComposer.NormalizeTuning(tuning), 2, 4);

    private static string ExclusionOption(string? path) =>
        string.IsNullOrWhiteSpace(path) ? string.Empty : $" --hostlist-exclude={QuoteWinwsPath(path)}";

    private static string ReQuoteToken(string token)
    {
        if (token.StartsWith("--lua-init=@", StringComparison.Ordinal))
            return FormatLuaInitArg(token["--lua-init=@".Length..]);
        if (token.StartsWith("--wf-raw=", StringComparison.Ordinal))
            return "--wf-raw=\"" + EscapeQuotedInterior(token["--wf-raw=".Length..]) + "\"";

        var eq = token.IndexOf('=');
        if (eq > 0 && token.StartsWith("--", StringComparison.Ordinal))
        {
            var key = token[..(eq + 1)];
            var val = token[(eq + 1)..];
            if (key is "--hostlist=" or "--hostlist-exclude=" or "--ipset=" or "--ipset-exclude=")
                return key + QuoteWinwsPath(val);
            if (val.Any(ch => char.IsWhiteSpace(ch) || ch > 0x7F))
                return key + "\"" + EscapeQuotedInterior(val) + "\"";
        }
        return token;
    }

    private static string EscapeQuotedInterior(string value)
    {
        var sb = new StringBuilder(value.Length + 4);
        var trailingSlashes = 0;
        foreach (var ch in value)
        {
            if (ch == '\\')
            {
                trailingSlashes++;
                sb.Append('\\');
            }
            else if (ch == '"')
            {
                if (trailingSlashes > 0) sb.Append('\\', trailingSlashes);
                sb.Append("\\\"");
                trailingSlashes = 0;
            }
            else
            {
                trailingSlashes = 0;
                sb.Append(ch);
            }
        }
        if (trailingSlashes > 0)
            sb.Append('\\', trailingSlashes);
        return sb.ToString();
    }
}
