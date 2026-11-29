using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Text.Json;
using VortexPass.Core.Services;

internal static class WarpAdaptiveTests
{
    public static async Task Run()
    {
        var routes = WarpAdaptiveSearch.Routes(proxy: false, overrideAvailable: true);
        Check(WarpAdaptiveSearch.Routes(true, true).All(WarpPreflight.SupportsLocalProxy),
            "Local proxy included an incompatible route");
        Check(WarpAdaptiveSearch.Routes(false, false).All(v => v.Endpoint is null),
            "Endpoint mutation attempted on an unknown client");

        var dll = NativeLibrary.Load(Path.GetFullPath("components/zapret/WinDivert.dll"));
        try
        {
            var compile = Marshal.GetDelegateForFunctionPointer<CompileFilter>(NativeLibrary.GetExport(dll, "WinDivertHelperCompileFilter"));
            foreach (var route in routes.Where(v => v.Masque != "h2-only"))
            {
                var commands = new HashSet<string>();
                foreach (var repeats in Enumerable.Range(2, 10))
                foreach (var cutoff in new[] { "n2", "n3", "d2" })
                foreach (var ttl in new[] { "default", "ttl3", "ttl5", "auto" })
                foreach (var any in route.Endpoint is null ? new[] { false } : new[] { false, true })
                {
                    var command = WarpUdpCatalog.Compose(WarpUdpCatalog.Encode(route.Protocol, route.Endpoint, new(repeats, cutoff, ttl, any)));
                    Check(commands.Add(command), "Two distinct model choices generated the same arguments");
                    Check(!Regex.IsMatch(command, @"(?:--filter-tcp|--wf-tcp|multisplit|badseq|md5sig|fake-tls)") &&
                        command.Contains("udp.SrcPort != 53 and udp.DstPort != 53"), "UDP rule escaped its scope");
                    Check(!Regex.IsMatch(command, @"--filter-udp=[^ ]*(?<!\d)53(?!\d)") &&
                        command.Contains("--ipset-ip="), "UDP profile affected DNS or lacked an IP filter");
                    Check(ttl != "auto" || !command.Contains("--dpi-desync-ttl="), "Fixed TTL conflicts with automatic TTL");
                }
                var representative = commands.First();
                var filter = representative.Split('"')[1];
                Check(compile(filter, 0, IntPtr.Zero, 0, out var error, out _) != 0,
                    "WinDivert rejected the capture filter: " + Marshal.PtrToStringAnsi(error));
            }
        }
        finally { NativeLibrary.Free(dll); }

        const string modelOutput = "[1,11,2,3,1]";
        var adaptive = WarpAdaptiveSearch.ParseProposal(modelOutput, routes);
        Check(adaptive.Endpoint == routes[1].Endpoint && adaptive.Bootstrap.Contains("11-d2-auto-1"), "Model parameters lost");
        foreach (var value in new[] { "[1,12,2,3,1]", "[1,11,3,3,1]", "[999,11,2,3,1]", "[1,11,2,3,1,0]",
            "[0,11,2,3,1]", "[1,11,2,3,true]", "[1,11,2,3,1.1]", """[1,11,2,3,"--wf-udp=53"]""" })
        {
            try { WarpAdaptiveSearch.ParseProposal(value, routes); throw new Exception("Bad model output accepted"); }
            catch (JsonException) { }
        }
        var h2Index = Array.FindIndex(routes.ToArray(), r => r.Masque == "h2-only");
        try
        {
            WarpAdaptiveSearch.ParseProposal($"[{h2Index},11,2,3,1]", routes);
            throw new Exception("UDP rules were applied to HTTP/2");
        }
        catch (JsonException) { }

        Check(WarpService.TryReadEndpointOverride("(user set) Override WARP endpoint: [2606:4700:103::2]:8443", out var endpoint) &&
            endpoint == "[2606:4700:103::2]:8443", "IPv6 override cannot round-trip");
        Check(WarpService.TryReadEndpointOverride("Override WARP endpoint:\r\nMode: WarpProxy", out var empty) && empty is null &&
            !WarpService.TryReadEndpointOverride("Override WARP endpoint: unrecognized", out _), "Unsafe assumption about override state");
        Check(WarpService.EndpointOverrideArguments(endpoint).SequenceEqual(new[] { "tunnel", "endpoint", "set", endpoint }) &&
            WarpService.EndpointOverrideArguments(null).Last() == "reset", "Endpoint restore lost native value");
        Check(WarpService.SupportsEndpointOverride("Commands:\n  set    Set override\n  reset  Remove override") &&
            !WarpService.SupportsEndpointOverride("Commands:\n  set    Set override"), "Override enabled without a rollback command");

        var attempts = new List<WarpTransportVariant>();
        var reported = new List<WarpTrialFeedback>();
        WarpTrialFeedback? first = null;
        var device = (Rules: "original-winws", Endpoint: endpoint, Pac: "original-PAC", Mode: "original-mode");
        var original = device;
        var restored = false;
        try
        {
            await WarpSettingsTransaction.ExecuteAsync(async token =>
            {
                await WarpAdaptiveSearch.RunAsync(routes, null, (history, _) =>
                {
                    first = history[0];
                    reported.Add(history[^1]);
                    return Task.FromResult<WarpTransportVariant?>(adaptive);
                }, async (candidate, number, deadline) =>
                {
                    attempts.Add(candidate);
                    device = (candidate.Bootstrap, candidate.Endpoint?.Authority, "candidate-PAC", candidate.Masque);
                    if (number == 1) await Task.Delay(Timeout.Infinite, deadline);
                    var stage = number == 2 ? WarpTrialStage.Endpoint : WarpTrialStage.Winws;
                    return new(candidate, stage, number == 2 ? WarpTrialFailure.Rejected : WarpTrialFailure.ProcessExited,
                        "attempt rejected", candidate.Endpoint is { } target ? [target.Authority] : [], "unknown");
                }, token, TimeSpan.FromMilliseconds(120));
            }, _ => throw new Exception("Failed search was committed"), _ =>
            {
                device = original;
                restored = true;
                return Task.CompletedTask;
            }, CancellationToken.None);
            throw new Exception("Exhausted search claimed success");
        }
        catch (WarpProxyUnavailableException) { }
        Check(restored && device == original, "Exhaustion did not restore winws, endpoint, mode and PAC");
        Check(attempts.Count == WarpAdaptiveSearch.MaxAttempts && attempts.Distinct().Count() == attempts.Count &&
            attempts[^2].Protocol == "wireguard" && attempts[^1].Masque == "h2-only", "Duplicate or missing fallback attempt");
        Check(first is { Stage: WarpTrialStage.Handshake, Failure: WarpTrialFailure.Timeout }, "Timeout was not passed to inference");
        Check(reported[0] is { Stage: WarpTrialStage.Endpoint, Failure: WarpTrialFailure.Rejected } &&
            reported[0].ObservedEndpoints.SequenceEqual(new[] { attempts[1].Endpoint!.Authority }) &&
            reported[1].Failure == WarpTrialFailure.ProcessExited, "Trial feedback was lost before inference");

        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        try
        {
            await WarpAdaptiveSearch.RunAsync(routes, null, (_, _) => throw new Exception("Late inference"),
                (_, _, _) => throw new Exception("Late tunnel attempt"), stopped.Token);
            throw new Exception("Cancellation produced a route");
        }
        catch (OperationCanceledException) { }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int CompileFilter([MarshalAs(UnmanagedType.LPStr)] string filter, int layer,
        IntPtr output, uint outputLength, out IntPtr error, out uint errorPosition);

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }
}
