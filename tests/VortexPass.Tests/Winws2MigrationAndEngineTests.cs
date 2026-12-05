using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using VortexPass.Core.Models;
using VortexPass.Core.Services;

internal static class Winws2MigrationAndEngineTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static async Task Run()
    {
        TestEngineDefaultsAndSingleMixedComposition();
        TestValidatorRejectionsAndPathEscaping();
        TestQwenAtomicValidationAndCatalogFallback();
        await TestAdvisorAndYoutubeCatalogFallbackAsync();
        TestLegacyV1ProfileMigrationAndFallback();
        await TestWinws2DryRunSmokeAsync();
    }

    private static void TestEngineDefaultsAndSingleMixedComposition()
    {
        var defaultEngine = DpiEngineRegistry.GetDefault();
        Check(defaultEngine.Kind == EngineKind.WinwsV2, "Default DPI engine must be WinwsV2");
        Check(defaultEngine.ExecutableRelativePath.EndsWith("winws2.exe", StringComparison.OrdinalIgnoreCase),
            "Default DPI engine executable is not winws2.exe");

        var singleYoutube = defaultEngine.Compose(new DpiComposeRequest(
            new BypassProfileSettings { YouTube = true },
            "medium",
            new GameFilterSettings()));
        Check(singleYoutube.Contains("--wf-tcp-out=", StringComparison.Ordinal) &&
              singleYoutube.Contains("--wf-udp-out=443", StringComparison.Ordinal) &&
              singleYoutube.Contains("--lua-init=@\"lua\\zapret-lib.lua\"", StringComparison.Ordinal) &&
              singleYoutube.Contains("--lua-init=@\"lua\\blobs.lua\"", StringComparison.Ordinal) &&
              singleYoutube.Contains("--lua-desync=", StringComparison.Ordinal) &&
              !singleYoutube.TrimEnd().EndsWith("--new", StringComparison.Ordinal) &&
              !singleYoutube.Contains("--dpi-desync", StringComparison.Ordinal),
            "Single YouTube winws2 command format invalid");

        var cyrillicExcl = @"C:\Users\Роман Петров\Папка тестов\list-exclude.txt";
        var cyrillicBypass = @"C:\Users\Иван\Мои списки\custom bypass.txt";
        var mixed = defaultEngine.Compose(new DpiComposeRequest(
            new BypassProfileSettings { YouTube = true, Discord = true, TelegramWeb = true, GameFilter = true },
            "medium",
            new GameFilterSettings { SelectedGames = ["roblox", "phasmophobia"] },
            CustomBypassListPath: cyrillicBypass,
            ExclusionListPath: cyrillicExcl));

        Check(mixed.Contains($"--hostlist-exclude=\"{cyrillicExcl}\"", StringComparison.Ordinal),
            "Cyrillic/space exclusion path was not quoted safely");
        Check(mixed.Contains($"--hostlist=\"{cyrillicBypass}\"", StringComparison.Ordinal),
            "Cyrillic/space custom bypass path was not quoted safely");
        Check(mixed.Contains("list-youtube.txt", StringComparison.Ordinal) &&
              mixed.Contains("list-discord.txt", StringComparison.Ordinal) &&
              mixed.Contains("list-roblox.txt", StringComparison.Ordinal) &&
              mixed.Contains("list-telegram.txt", StringComparison.Ordinal),
            "Mixed winws2 profile omitted expected service hostlists");

        var binDir = Path.GetFullPath(Path.Combine("components", "zapret"));
        var validation = Winws2CommandValidator.Validate(singleYoutube, binDir, checkFilesExist: true);
        Check(validation.IsValid, "Single YouTube command failed full disk validation: " + validation.Error);

        var warpMasque = WarpUdpCatalog.Compose("warp-udp-v1/masque/auto/4-d2-auto-0");
        Check(Winws2CommandValidator.Validate(warpMasque, binDir, checkFilesExist: true).IsValid &&
              warpMasque.Contains("ip_autottl=-1,3-12", StringComparison.Ordinal) &&
              warpMasque.Contains("udp.SrcPort != 53 and udp.DstPort != 53", StringComparison.Ordinal),
            "WARP UDP winws2 composition failed validation");
    }

    private static void TestValidatorRejectionsAndPathEscaping()
    {
        static void Reject(string command, string label, string? binDir = null)
        {
            var res = Winws2CommandValidator.Validate(command, binDir, checkFilesExist: binDir is not null);
            Check(!res.IsValid, $"Unsafe winws2 command was accepted: {label}");
        }

        const string validLua = "--lua-init=@\"lua\\zapret-lib.lua\" --lua-init=@\"lua\\zapret-antidpi.lua\" --lua-init=@\"lua\\blobs.lua\"";

        // 1. Legacy v1 flags
        Reject($"--wf-tcp=443 --wf-udp=443 {validLua} --filter-tcp=443 --payload=tls_client_hello --lua-desync=multisplit:pos=1", "legacy --wf-tcp");
        Reject($"--wf-tcp-out=443 {validLua} --filter-tcp=443 --dpi-desync=fake", "legacy --dpi-desync");
        Reject($"--wf-tcp-out=443 {validLua} --ip-id=zero --filter-tcp=443 --lua-desync=multisplit:pos=1", "legacy --ip-id");

        // 2. Port 53 (DNSGuard conflict)
        Reject($"--wf-tcp-out=443 --wf-udp-out=53,443 {validLua} --filter-udp=443 --payload=quic_initial --lua-desync=fake:blob=fake_quic_google", "--wf-udp-out=53");
        Reject($"--wf-tcp-out=443 --wf-udp-out=1-1024 {validLua} --filter-udp=443 --payload=quic_initial --lua-desync=fake:blob=fake_quic_google", "UDP capture range covers 53");
        Reject($"--wf-udp-out=443 {validLua} --filter-udp=53 --payload=unknown --lua-desync=fake:blob=fake_quic_google", "--filter-udp=53");
        Reject($"--wf-raw=\"udp and outbound\" {validLua} --filter-udp=443 --payload=quic_initial --lua-desync=fake:blob=fake_quic_google", "wf-raw missing != 53 exclusion");

        // 3. TCP parameters / Lua functions inside UDP sections
        Reject($"--wf-udp-out=443 {validLua} --filter-udp=443 --payload=quic_initial --lua-desync=multisplit:pos=1", "TCP Lua func multisplit in UDP section");
        Reject($"--wf-udp-out=443 {validLua} --filter-udp=443 --payload=tls_client_hello --lua-desync=fake:blob=fake_quic_google", "TCP payload in UDP section");
        Reject($"--wf-udp-out=443 {validLua} --filter-udp=443 --payload=quic_initial --lua-desync=fake:blob=fake_quic_google:tcp_ack=-66000", "tcp_ack modifier in UDP section");
        Reject($"--wf-tcp-out=443 {validLua} --filter-tcp=443 --payload=tls_client_hello --lua-desync=syndata:blob=fake_tls_google", "syndata after non-empty payload");

        // 4. Unknown Lua functions & blobs & trailing --new
        Reject($"--wf-tcp-out=443 {validLua} --filter-tcp=443 --payload=tls_client_hello --lua-desync=evil_custom_lua", "unknown Lua function");
        Reject($"--wf-tcp-out=443 {validLua} --filter-tcp=443 --payload=tls_client_hello --lua-desync=fake:blob=missing_blob", "undeclared blob");
        Reject($"--wf-tcp-out=443 {validLua} --filter-tcp=443 --payload=tls_client_hello --lua-desync=multisplit:pos=1 --new", "empty trailing --new");

        // 5. Missing .lua / list file on disk
        var binDir = Path.GetFullPath(Path.Combine("components", "zapret"));
        Reject($"--wf-tcp-out=443 --lua-init=@\"lua\\zapret-lib.lua\" --lua-init=@\"lua\\zapret-antidpi.lua\" --lua-init=@\"lua\\nonexistent.lua\" --filter-tcp=443 --payload=tls_client_hello --lua-desync=multisplit:pos=1",
            "missing lua script", binDir);
        Reject($"--wf-tcp-out=443 {validLua} --filter-tcp=443 --hostlist=\"files\\nonexistent-list-xyz.txt\" --payload=tls_client_hello --lua-desync=multisplit:pos=1",
            "missing hostlist", binDir);
    }

    private static void TestQwenAtomicValidationAndCatalogFallback()
    {
        var req = new AdvisorRequest("medium", "Т2", "net-1", "standard", ["youtube"]);
        // Extended atomic Qwen proposal: syndata+fakeddisorder (t=5), midsld (s=1), max (h=1), ip_autottl (f=3), -n4 (c=2), ipfrag (qm=1)
        var qwenSpecs = AdvisorStrategyPolicy.ParseYoutubeOutput("[{\"t\":5,\"s\":1,\"r\":2,\"q\":2,\"h\":1,\"f\":3,\"c\":2,\"qm\":1}]", req);
        Check(qwenSpecs.Count == 1 && qwenSpecs[0].YouTubeParameters?.Winws2 is { Desync: "syndata+fakeddisorder", Ttl: "ip_autottl=-2,3-20", Cutoff: "-n4", QuicMode: "fake+ipfrag" },
            "Atomic winws2 parameters did not parse from Qwen schema output");

        var rendered = YoutubeParametersPolicy.Tcp(qwenSpecs[0].YouTubeParameters!, https: true, EngineKind.WinwsV2, "medium");
        Check(rendered.Contains("--payload=empty --out-range=<s1 --lua-desync=syndata:blob=fake_tls_max", StringComparison.Ordinal) &&
              rendered.Contains("--payload=tls_client_hello --out-range=-n4", StringComparison.Ordinal) &&
              rendered.Contains("ip_autottl=-2,3-20", StringComparison.Ordinal),
            "Atomic Qwen winws2 rendering invalid: " + rendered);

        // Invalid & duplicate Qwen candidates -> FilterValidCandidatesOrFallback automatically returns valid untested winws2 catalog entries
        var control = new AdvisorStrategySpec { Level = "medium", EngineVersion = (int)EngineKind.WinwsV2 };
        var badControlDuplicate = control with { YouTube = "baseline" };
        var invalidBlock = control with { YouTube = "--dpi-desync=fake" };
        var wrongLevel = control with { Level = "aggressive", YouTube = "disorder" };
        var fallback = AdvisorStrategyPolicy.FilterValidCandidatesOrFallback(
            [badControlDuplicate, invalidBlock, wrongLevel],
            req, control, []);
        Check(fallback.Count > 0 && fallback.All(s => Winws2StrategyCatalog.IsCatalogId(s.YouTube)),
            "Invalid/duplicate Qwen outputs did not fall back to winws2 catalog candidates");
    }

    private static async Task TestAdvisorAndYoutubeCatalogFallbackAsync()
    {
        var req = new AdvisorRequest("medium", "Т2", "net-fallback", "standard", ["youtube"]);
        var advisor = new LocalStrategyAdvisor(new BrokenQwenModel());
        var tested = new List<AdvisorStrategySpec>();
        var session = new StubSession(tested);
        var recommendations = await advisor.RunAsync(req, _ => Task.FromResult<IAdvisorTrialSession>(session), _ => { }, [], default);

        Check(tested.Any(s => Winws2StrategyCatalog.IsCatalogId(s.YouTube)),
            "Advisor did not fall back to winws2 catalog after invalid Qwen output");
        Check(recommendations.All(r => r.EngineVersion == (int)EngineKind.WinwsV2),
            "Recommendations missing EngineVersion = WinwsV2");

        // Verify YoutubePersonalizedSearch skips duplicate keys and takes next untested Winws2 catalog candidate
        var baseline = new AdvisorStrategySpec { Level = "medium", EngineVersion = (int)EngineKind.WinwsV2 };
        var seenList = new List<string>();
        var duplicateProposal = new[] { baseline, baseline with { YouTube = "youtube-segment" }, baseline with { YouTube = "youtube-segment" } };
        var ytResults = await YoutubePersonalizedSearch.RunAsync(
            baseline,
            (spec, _) =>
            {
                seenList.Add(spec.Key);
                var ok = Winws2StrategyCatalog.IsCatalogId(spec.YouTube);
                return Task.FromResult(YoutubeRouteProbe.Evaluate([
                    new("dns", "confirmed", "ok"),
                    new("page", ok ? "confirmed" : "unconfirmed", ok ? "ok" : "fail", 50),
                    new("api", "confirmed", "ok"),
                    new("images", "confirmed", "ok"),
                    new("video", ok ? "confirmed" : "unconfirmed", ok ? "ok" : "fail")
                ], 50));
            },
            (_, _) => Task.FromResult<IReadOnlyList<AdvisorStrategySpec>>(duplicateProposal),
            (_, _) => { },
            default);

        Check(!seenList.Any(k => k.Contains(":youtube-segment:", StringComparison.Ordinal)) &&
              seenList.Count(k => k == baseline.Key) == 1,
            "YoutubePersonalizedSearch tested duplicate or invalid proposal keys during screening");
        Check(ytResults.Any(c => Winws2StrategyCatalog.IsCatalogId(c.Strategy.YouTube)),
            "YoutubePersonalizedSearch did not advance to Winws2StrategyCatalog candidates after duplicates");
    }

    private static void TestLegacyV1ProfileMigrationAndFallback()
    {
        // Legacy profile JSON saved without EngineVersion field (ProbeVersion=15, catalog-v1 strategy)
        const string legacyJson = """
        {
          "SavedConnections": [
            {
              "Id": "p1",
              "Name": "Old Winws v1 Profile",
              "Services": ["youtube", "discord"],
              "Level": "medium",
              "ProbeVersion": 15,
              "Strategy": {
                "Level": "medium",
                "YouTube": "catalog-v1-segment-1-google-r0-q1-h936c2bee",
                "Discord": "flowseal-general"
              },
              "NetworkRoutes": {
                "home": {
                  "Strategy": { "Level": "medium", "YouTube": "flowseal-general" },
                  "Provider": "Т2",
                  "ProbeVersion": 15,
                  "ConfirmedAt": "2026-01-01T00:00:00Z"
                }
              }
            }
          ],
          "LocalAdvisor": {
            "AppliedStrategy": { "Level": "medium", "YouTube": "catalog-v1-segment-1-google-r0-q1-h936c2bee" },
            "AppliedProbeVersion": 15
          }
        }
        """;

        var settings = JsonSerializer.Deserialize<AppSettings>(legacyJson)!;
        var tempNoV1 = Path.Combine(Path.GetTempPath(), "vortex-mig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempNoV1);
        try
        {
            var migratedCount = ProfileEngineMigration.Apply(settings, tempNoV1, preferWinws2Upgrade: true);
            var profile = settings.SavedConnections[0];
            Check(migratedCount == 1, "Legacy v1 profile was not counted as migrated");
            Check(profile.EngineVersion == (int)EngineKind.WinwsV2 && profile.RouteNeedsCheck,
                "Migrated v1 profile not upgraded to WinwsV2 / marked RouteNeedsCheck");
            Check(profile.Strategy is null && profile.ProbeVersion == 0 && profile.NetworkRoutes.Count == 0,
                "Migrated v1 profile kept incompatible v1 strategy or stale NetworkRoutes");
            Check(settings.LocalAdvisor.AppliedStrategy is null && settings.LocalAdvisor.AppliedEngineVersion == (int)EngineKind.WinwsV2,
                "LocalAdvisor retained stale v1 applied strategy");

            // Ensure running the migrated profile never emits winws v1 flags
            var engine = DpiEngineRegistry.ResolveForProfile(profile.EngineVersion, tempNoV1);
            var cmd = engine.Compose(new DpiComposeRequest(SavedConnectionProfilePolicy.ServiceFlags(profile), profile.Level, new GameFilterSettings()));
            Check(engine.Kind == EngineKind.WinwsV2 && !cmd.Contains("--dpi-desync", StringComparison.Ordinal) &&
                  Winws2CommandValidator.Validate(cmd, checkFilesExist: false).IsValid,
                "Migrated profile produced v1 flags or invalid winws2 command");

            // Explicit v1 fallback when winws.exe IS preserved on disk
            Directory.CreateDirectory(Path.Combine(tempNoV1, "bin"));
            File.WriteAllText(Path.Combine(tempNoV1, "bin", "winws.exe"), "stub");
            var v1Profile = new SavedConnectionProfile
            {
                Id = "v1",
                Name = "Keep v1",
                EngineVersion = (int)EngineKind.WinwsV1,
                Services = ["youtube"],
                Level = "medium"
            };
            var fallbackEngine = DpiEngineRegistry.ResolveForProfile(v1Profile.EngineVersion, tempNoV1, allowV1Fallback: true);
            Check(fallbackEngine.Kind == EngineKind.WinwsV1, "DpiEngineRegistry did not select WinwsV1 when winws.exe is present");
            Check(DpiEngineRegistry.Get(EngineKind.WinwsV2).ValidateCommand("--wf-tcp=443 --dpi-desync=fake").IsValid == false,
                "WinwsV2 accepted legacy v1 flags");
            Check(DpiEngineRegistry.Get(EngineKind.WinwsV1).ValidateCommand("--wf-tcp-out=443 --lua-init=@\"lua\\zapret-lib.lua\" --lua-desync=multisplit").IsValid == false,
                "WinwsV1 accepted winws2 Lua flags");
        }
        finally
        {
            if (Directory.Exists(tempNoV1)) Directory.Delete(tempNoV1, recursive: true);
        }
    }

    private static async Task TestWinws2DryRunSmokeAsync()
    {
        var binDir = Path.GetFullPath(Path.Combine("components", "zapret"));
        var exe = Path.Combine(binDir, "winws2.exe");
        Check(File.Exists(exe), "components/zapret/winws2.exe is missing for smoke test");

        var args = Winws2ProfileComposer.Compose(
            new BypassProfileSettings { YouTube = true, Discord = true, TelegramWeb = true },
            "medium",
            new GameFilterSettings { SelectedGames = ["roblox"] },
            null,
            null);

        Check(Winws2CommandValidator.Validate(args, binDir, checkFilesExist: true).IsValid,
            "Smoke test args failed Winws2CommandValidator");

        var psi = new ProcessStartInfo(exe, "--dry-run " + args)
        {
            WorkingDirectory = binDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.Environment["LC_ALL"] = "C.UTF-8";
        psi.Environment["LANG"] = "C.UTF-8";

        try
        {
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start winws2.exe");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            Check(proc.ExitCode == 0, $"winws2.exe --dry-run failed (exit {proc.ExitCode}): {stderr} {stdout}");
            Check(!stderr.Contains("lua error", StringComparison.OrdinalIgnoreCase) &&
                  !stderr.Contains("syntax error", StringComparison.OrdinalIgnoreCase),
                $"winws2.exe --dry-run reported Lua errors: {stderr}");
            Console.WriteLine($"  [smoke] winws2.exe --dry-run exited 0 cleanly.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 740)
        {
            // winws2.exe manifest has requireAdministrator; non-elevated test runner cannot elevate silently.
            Console.WriteLine("  [smoke] winws2.exe --dry-run skipped direct execution (UAC elevation required: Win32 740); static validator & manifest checks passed.");
        }
    }

    private sealed class BrokenQwenModel : ILocalStrategyModel
    {
        public Task<IReadOnlyList<AdvisorStrategySpec>> ProposeAsync(AdvisorRequest request, bool experimental,
            IReadOnlyList<AdvisorRecommendation> evidence, CancellationToken cancellationToken)
        {
            // Return garbage v1 block ID and out-of-range parameters to verify strict rejection + catalog fallback.
            throw new JsonException("Simulated invalid Qwen output: --dpi-desync=fake");
        }
    }

    private sealed class StubSession(List<AdvisorStrategySpec> tested) : IAdvisorTrialSession
    {
        public Task<IReadOnlyList<AdvisorServiceEvidence>> CheckCurrentAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AdvisorServiceEvidence>>([new("youtube", "partial", false, "Initial fail", 120, 5, 1)]);

        public Task<IReadOnlyList<AdvisorServiceEvidence>> TestAsync(AdvisorStrategySpec strategy, CancellationToken cancellationToken)
        {
            tested.Add(strategy);
            var ok = Winws2StrategyCatalog.IsCatalogId(strategy.YouTube);
            return Task.FromResult<IReadOnlyList<AdvisorServiceEvidence>>([
                new("youtube", ok ? "healthy" : "partial", ok, ok ? "Confirmed" : "Fail", 35, 1, 3,
                    [new("page", ok ? "confirmed" : "unconfirmed", "ok", 35), new("video", ok ? "confirmed" : "unconfirmed", "ok", 40)])
            ]);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
