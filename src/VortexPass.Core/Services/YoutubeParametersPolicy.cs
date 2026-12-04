using VortexPass.Core.Models;
namespace VortexPass.Core.Services;
public static class YoutubeParametersPolicy
{
    public const int SearchVersion = 2;

    public static YoutubeParameters Normalize(YoutubeParameters p)
    {
        if (p.Winws2 is { } w2)
        {
            var normalizedAtomic = Winws2StrategyCatalog.NormalizeAtomicParams(w2, "aggressive");
            var tpl = normalizedAtomic.Blob switch
            {
                "fake_tls_max" => "max",
                "fake_tls_4pda" => "4pda",
                _ => null
            };
            var technique = normalizedAtomic.Desync switch
            {
                "multidisorder" => "disorder",
                "fake+multisplit" or "fakedsplit" => "fakeSplit",
                "fake+multidisorder" or "syndata+fakeddisorder" or "fakeddisorder" => "fakeDisorder",
                "hostfakesplit" => "hostFake",
                _ => "split"
            };
            var splitPattern = normalizedAtomic.Pos switch
            {
                "1" => "firstByte",
                "midsld" => "sni",
                _ => "firstAndSni"
            };
            return p with
            {
                TcpTechnique = technique,
                SplitPattern = splitPattern,
                FakeRepeats = normalizedAtomic.Repeats,
                QuicRepeats = normalizedAtomic.QuicRepeats,
                TemplateId = tpl,
                Winws2 = normalizedAtomic
            };
        }

        return p.TcpTechnique is "split" or "disorder"
            ? p with { FakeRepeats = 0, TemplateId = null }
            : p.TemplateId == "google"
                ? p with { TemplateId = null }
                : p;
    }

    public static void Validate(YoutubeParameters p, string level)
    {
        if (p.Winws2 is { } w2)
        {
            Winws2StrategyCatalog.ValidateAtomicParams(w2, level);
            var normalized = Normalize(p);
            if (p != normalized)
                throw new ArgumentException("Ненормализованные winws2-параметры YouTube.");
            return;
        }

        if (!StrategyCatalog.Templates.Any(t => t.Id == (p.TemplateId ?? "google")) || p != Normalize(p) ||
            p.TcpTechnique is not ("split" or "disorder" or "fakeSplit" or "fakeDisorder") ||
            level == "light" && p.TcpTechnique != "split" ||
            p.SplitPattern is not ("firstByte" or "firstAndSni" or "sni") ||
            p.QuicRepeats is < 1 or > 4 ||
            (p.TcpTechnique.StartsWith("fake", StringComparison.Ordinal)
                ? !new[] { 1, 2, 4, 6 }.Contains(p.FakeRepeats) || p.FakeRepeats > AdvisorStrategyPolicy.MaxTcpRepeats(level)
                : p.FakeRepeats != 0))
            throw new ArgumentException("Недопустимые индивидуальные параметры YouTube");
    }

    public static string Tcp(YoutubeParameters p, bool https, EngineKind engine = EngineKind.WinwsV2, string level = "medium")
    {
        if (engine == EngineKind.WinwsV1)
        {
            if (!https) return "--dpi-desync=multisplit --dpi-desync-split-pos=method+2 --dpi-desync-cutoff=n3";
            var technique = p.TcpTechnique switch { "split" => "multisplit", "disorder" => "multidisorder", "fakeSplit" => "fake,multisplit", _ => "fake,multidisorder" };
            var split = p.SplitPattern switch { "firstByte" => "1", "sni" => "midsld", _ => "1,midsld" };
            var template = StrategyCatalog.Templates.Single(t => t.Id == (p.TemplateId ?? "google"));
            return $"--dpi-desync={technique} --dpi-desync-split-pos={split}" +
                   (p.FakeRepeats > 0 ? $" --dpi-desync-repeats={p.FakeRepeats} --dpi-desync-fooling=badseq --dpi-desync-fake-tls={template.Path} --dpi-desync-fake-tls-mod=rnd,dupsid,sni={template.Sni}" : "") +
                   " --dpi-desync-cutoff=n3";
        }

        var atomic = p.Winws2 ?? Winws2ProfileComposer.ConvertLegacyYoutubeParameters(p, level);
        return Winws2StrategyCatalog.RenderTcpDesync(atomic, https, level);
    }

    public static object Schema(string level) => new
    {
        type = "object",
        additionalProperties = false,
        properties = new
        {
            tcpTechnique = new { type = "string", @enum = level == "light" ? new[] { "split" } : new[] { "split", "disorder", "fakeSplit", "fakeDisorder" } },
            splitPattern = new { type = "string", @enum = new[] { "firstByte", "firstAndSni", "sni" } },
            fakeRepeats = new { type = "integer", @enum = new[] { 1, 2, 4, 6 }.Where(n => n <= AdvisorStrategyPolicy.MaxTcpRepeats(level)).ToArray() },
            quicRepeats = new { type = "integer", @enum = new[] { 1, 2, 3, 4 } }
        },
        required = new[] { "tcpTechnique", "splitPattern", "fakeRepeats", "quicRepeats" }
    };
}
