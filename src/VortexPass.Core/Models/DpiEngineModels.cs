using System.Text.Json.Serialization;

namespace VortexPass.Core.Models;

public enum EngineKind
{
    WinwsV1 = 1,
    WinwsV2 = 2
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Winws2AtomicParams(
    string Desync = "multisplit",
    string Pos = "1,midsld",
    string Blob = "fake_tls_google",
    string TlsMod = "none",
    string Fooling = "none",
    string Ttl = "none",
    int Repeats = 2,
    string Cutoff = "-n3",
    int SeqOvl = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SeqOvlPattern = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? IpId = null,
    int QuicRepeats = 2,
    string QuicBlob = "fake_quic_google",
    string QuicCutoff = "-d2",
    string QuicTtl = "none",
    string QuicMode = "fake",
    int QuicIpFragPos = 8)
{
    [JsonIgnore]
    public string Key =>
        $"{Desync}:{Pos}:{Blob}:{TlsMod}:{Fooling}:{Ttl}:r{Repeats}:{Cutoff}:ovl{SeqOvl}:{SeqOvlPattern ?? "-"}:{IpId ?? "-"}" +
        $":q{QuicMode}/r{QuicRepeats}/{QuicBlob}/{QuicCutoff}/{QuicTtl}/f{QuicIpFragPos}";
}

public sealed record DpiComposeRequest(
    BypassProfileSettings Profiles,
    string Level,
    GameFilterSettings GameFilter,
    string? CustomBypassListPath = null,
    string? ExclusionListPath = null,
    int Tuning = 0,
    bool IncludeWarpBootstrap = false,
    bool WarpCompatibilityMode = false,
    bool MobileCompatibilityMode = false,
    string YoutubeTransport = "auto",
    string DiscordVoiceMode = "auto",
    string TelegramStrategy = "strong",
    string YoutubeMobileStrategy = "primary",
    string DiscordMobileStrategy = "primary",
    AdvisorStrategySpec? AdvisorStrategy = null,
    IReadOnlyList<SiteRule>? SiteRules = null);

public sealed record Winws2ValidationResult(bool IsValid, string? Error, IReadOnlyList<string> ReferencedFiles, IReadOnlyList<string> ReferencedBlobs)
{
    public static Winws2ValidationResult Ok(IReadOnlyList<string> files, IReadOnlyList<string> blobs) =>
        new(true, null, files, blobs);

    public static Winws2ValidationResult Fail(string error) =>
        new(false, error, [], []);
}
