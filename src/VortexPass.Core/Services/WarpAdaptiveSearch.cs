using System.Text.Json;

namespace VortexPass.Core.Services;

public enum WarpTrialStage { Registration, Configuration, Winws, Endpoint, Handshake, Socks5, Https }
public enum WarpTrialFailure { Timeout, ProcessExited, Rejected, CheckFailed }

public sealed record WarpTrialFeedback(WarpTransportVariant Variant, WarpTrialStage Stage,
    WarpTrialFailure Failure, string Detail, IReadOnlyList<string> ObservedEndpoints, string ObservedTransport);

public static class WarpAdaptiveSearch
{
    public const int BudgetSeconds = 115;
    public const int MaxAttempts = 6;
    public const int AttemptSeconds = 14;
    private static readonly WarpUdpStrategy[] ReserveBlocks =
    [
        new(4, "d2", "auto", false), new(8, "n3", "default", false),
        new(6, "n2", "ttl5", false), new(11, "d2", "ttl3", false)
    ];

    public static IReadOnlyList<WarpTransportVariant> Routes(bool proxy, bool overrideAvailable)
    {
        var routes = new List<WarpTransportVariant> { new("masque", "h3-only", "none") };
        if (overrideAvailable)
            routes.AddRange(WarpUdpCatalog.Endpoints.Where(e => e.Protocol == "masque")
                .Select(e => new WarpTransportVariant("masque", "h3-only", "none", e)));
        if (!proxy)
        {
            routes.Add(new("wireguard", "h3-with-h2-fallback", "none"));
            routes.Add(new("masque", "h2-only", "none"));
            if (overrideAvailable)
                routes.AddRange(WarpUdpCatalog.Endpoints.Where(e => e.Protocol == "wireguard")
                    .Select(e => new WarpTransportVariant("wireguard", "h3-with-h2-fallback", "none", e)));
        }
        return routes;
    }

    public static WarpTransportVariant ParseProposal(string json, IReadOnlyList<WarpTransportVariant> routes)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() != 5)
            throw new JsonException("Ожидался один структурированный вариант WARP.");
        var values = doc.RootElement.EnumerateArray().Select(value =>
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number :
                throw new JsonException("Ожидалось целое число WARP.")).ToArray();
        var index = values[0];
        if (index < 0 || index >= routes.Count) throw new JsonException("Маршрут вне каталога WARP.");
        var route = routes[index];
        if (values[1..].All(value => value == 0)) return route;
        var block = WarpUdpCatalog.DecodeModelBlock(values[1], values[2], values[3], values[4]);
        if (route.Masque != "h2-only" && WarpUdpCatalog.IsValid(block, route.Endpoint))
            return route with { Bootstrap = WarpUdpCatalog.Encode(route.Protocol, route.Endpoint, block) };
        throw new JsonException("Параметры выхода модели не подходят для выбранного транспорта.");
    }

    private static IEnumerable<WarpTransportVariant> Reserves(IReadOnlyList<WarpTransportVariant> routes)
    {
        // Spread the no-modification pretests across eligible native transports.
        var primary = routes[0];
        yield return primary;
        foreach (var route in routes.Where(r => r.Endpoint is null && r != primary)) yield return route;
        foreach (var block in ReserveBlocks)
        {
            var udpRoutes = routes.Where(r => r.Masque != "h2-only");
            foreach (var route in udpRoutes)
                yield return route with { Bootstrap = WarpUdpCatalog.Encode(route.Protocol, route.Endpoint, block) };
        }
        foreach (var route in routes) yield return route;
    }

    public static async Task<WarpTransportVariant> RunAsync(IReadOnlyList<WarpTransportVariant> routes, WarpTransportVariant? cached,
        Func<IReadOnlyList<WarpTrialFeedback>, CancellationToken, Task<WarpTransportVariant?>> propose,
        Func<WarpTransportVariant, int, CancellationToken, Task<WarpTrialFeedback?>> tryRoute,
        CancellationToken token, TimeSpan? attemptTime = null, TimeSpan? searchTime = null)
    {
        var history = new List<WarpTrialFeedback>();
        var tested = new HashSet<WarpTransportVariant>();
        var reserves = Reserves(routes);
        var initial = cached ?? routes[0];
        var endpointPretest = routes.FirstOrDefault(r => r.Endpoint is { Port: not 443 } && r.Protocol == "masque" && r.Endpoint != initial.Endpoint);
        var wireGuard = routes.FirstOrDefault(r => r.Protocol == "wireguard" && r.Endpoint is not null)
            ?? routes.FirstOrDefault(r => r.Protocol == "wireguard");
        var tcpFallback = routes.FirstOrDefault(r => r.Masque == "h2-only");
        var perAttempt = attemptTime ?? TimeSpan.FromSeconds(AttemptSeconds);
        var searchWatch = System.Diagnostics.Stopwatch.StartNew();
        var searchLimit = searchTime ?? TimeSpan.FromSeconds(BudgetSeconds - 9);
        for (var i = 0; i < MaxAttempts; i++)
        {
            token.ThrowIfCancellationRequested();
            var priority = i switch
            {
                0 => initial,
                1 => endpointPretest,
                MaxAttempts - 2 => wireGuard,
                MaxAttempts - 1 => tcpFallback,
                _ => null
            };
            var priorityAvailable = priority is not null && !tested.Contains(priority);
            var timeForInference = searchLimit - searchWatch.Elapsed - perAttempt * (i < 4 && tcpFallback is not null ? 3 : 1);
            WarpTransportVariant? next = priorityAvailable ? priority : null;
            if (!priorityAvailable && timeForInference >= TimeSpan.FromSeconds(2))
            {
                using var model = CancellationTokenSource.CreateLinkedTokenSource(token);
                model.CancelAfter(timeForInference);
                try { next = await propose(history.ToArray(), model.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
            else if (!priorityAvailable && i == 3 && tcpFallback is not null)
                continue; // Keep enough time for the system transport fallbacks.
            if (next is null || tested.Contains(next)) next = reserves.FirstOrDefault(v => !tested.Contains(v));
            if (next is null) break;
            tested.Add(next);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(perAttempt);
            WarpTrialFeedback? result;
            try { result = await tryRoute(next, tested.Count, attempt.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { result = new(next, WarpTrialStage.Handshake, WarpTrialFailure.Timeout, "Истекло время попытки", [], "unknown"); }
            token.ThrowIfCancellationRequested();
            if (result is null) return next;
            history.Add(result);
        }
        throw new WarpProxyUnavailableException(history.Count == 0 ? "Список маршрутов WARP исчерпан." :
            $"Маршрут WARP не подтверждён. Последний отказ ({history[^1].Stage}): {history[^1].Detail}");
    }

    public static WarpTransportVariant? FindCached(IEnumerable<WarpVerifiedVariant> verified, string key,
        IReadOnlyList<WarpTransportVariant> routes)
    {
        foreach (var cached in verified.Where(v => v.NetworkDnsClientKey == key).OrderByDescending(v => v.CheckedAt))
        {
            var variant = cached.Variant;
            if (!routes.Contains(variant with { Bootstrap = "none" })) continue;
            if (variant.Bootstrap == "none") return variant;
            if (!WarpUdpCatalog.IsCatalogMode(variant.Bootstrap) || variant.Masque == "h2-only") continue;
            var prefix = "warp-udp-v1/" + variant.Protocol + "/" + (variant.Endpoint?.Authority ?? "auto") + "/";
            if (!variant.Bootstrap.StartsWith(prefix, StringComparison.Ordinal)) continue;
            try { WarpUdpCatalog.Compose(variant.Bootstrap); return variant; }
            catch (ArgumentException) { }
        }
        return null;
    }
}
