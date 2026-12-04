using VortexPass.Core.Models;

namespace VortexPass.Core.Services;

/// <summary>
/// Abstraction over the underlying zapret DPI bypass engine (winws v1 vs winws2 + Lua).
/// Separates CLI composition, validation, and executable selection from launchers and profiles.
/// </summary>
public interface IDpiEngine
{
    EngineKind Kind { get; }
    string Name { get; }
    string DisplayVersion { get; }
    string ExecutableRelativePath { get; }
    string Compose(DpiComposeRequest request);
    string ComposeWarpBootstrap(string tcpMode = "default");
    string ComposeYoutubeOnly(string original, AdvisorStrategySpec baseline, AdvisorStrategySpec candidate);
    string ApplyRobloxTcpBlock(string command, string block, string level);
    string ComposeWarpUdp(string mode);
    Winws2ValidationResult ValidateCommand(string command, string? binDirectory = null, bool checkFilesExist = true);
    bool IsCommandCompatible(string command);
    string FormatReadableArguments(string command, int maxLength = 2000);
}

public sealed class WinwsV2Engine : IDpiEngine
{
    public static WinwsV2Engine Instance { get; } = new();

    private WinwsV2Engine() { }

    public EngineKind Kind => EngineKind.WinwsV2;
    public string Name => "winws2 (zapret2 + Lua)";
    public string DisplayVersion => Winws2StrategyCatalog.EngineVersion;
    public string ExecutableRelativePath => Path.Combine("bin", "winws2.exe");

    public string Compose(DpiComposeRequest request) => Winws2ProfileComposer.Compose(request);

    public string ComposeWarpBootstrap(string tcpMode = "default") =>
        Winws2ProfileComposer.ComposeWarpBootstrap(tcpMode);

    public string ComposeYoutubeOnly(string original, AdvisorStrategySpec baseline, AdvisorStrategySpec candidate) =>
        Winws2ProfileComposer.ComposeYoutubeOnly(original, baseline, candidate);

    public string ApplyRobloxTcpBlock(string command, string block, string level) =>
        Winws2ProfileComposer.ApplyRobloxTcpBlock(command, block, level);

    public string ComposeWarpUdp(string mode) => WarpUdpCatalog.ComposeV2(mode);

    public Winws2ValidationResult ValidateCommand(string command, string? binDirectory = null, bool checkFilesExist = true) =>
        Winws2CommandValidator.Validate(command, binDirectory, checkFilesExist);

    public bool IsCommandCompatible(string command) =>
        Winws2CommandValidator.Validate(command, binDirectory: null, checkFilesExist: false).IsValid;

    public string FormatReadableArguments(string command, int maxLength = 2000) =>
        Winws2ProfileComposer.FormatReadableArguments(command, maxLength);
}

public sealed class WinwsV1Engine : IDpiEngine
{
    public static WinwsV1Engine Instance { get; } = new();

    private WinwsV1Engine() { }

    public EngineKind Kind => EngineKind.WinwsV1;
    public string Name => "winws (zapret v1 legacy)";
    public string DisplayVersion => $"winws v1 (Flowseal {WinwsProfileComposer.FlowsealVersion})";
    public string ExecutableRelativePath => Path.Combine("bin", "winws.exe");

    public string Compose(DpiComposeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return WinwsProfileComposer.ComposeV1(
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

    public string ComposeWarpBootstrap(string tcpMode = "default") =>
        WinwsProfileComposer.ComposeWarpBootstrapV1(tcpMode);

    public string ComposeYoutubeOnly(string original, AdvisorStrategySpec baseline, AdvisorStrategySpec candidate) =>
        WinwsProfileComposer.ComposeYoutubeOnlyV1(original, baseline, candidate);

    public string ApplyRobloxTcpBlock(string command, string block, string level) =>
        WinwsProfileComposer.ApplyRobloxTcpBlockV1(command, block, level);

    public string ComposeWarpUdp(string mode) => WarpUdpCatalog.ComposeV1(mode);

    public Winws2ValidationResult ValidateCommand(string command, string? binDirectory = null, bool checkFilesExist = true)
    {
        if (string.IsNullOrWhiteSpace(command))
            return Winws2ValidationResult.Fail("Команда winws v1 пуста.");
        if (!IsCommandCompatible(command))
            return Winws2ValidationResult.Fail("Флаги winws2 (--lua-desync/--lua-init/--wf-tcp-out) несовместимы с winws.exe v1.");
        return Winws2ValidationResult.Ok([], []);
    }

    public bool IsCommandCompatible(string command) =>
        !string.IsNullOrWhiteSpace(command) &&
        !command.Contains("--lua-desync=", StringComparison.Ordinal) &&
        !command.Contains("--lua-init=", StringComparison.Ordinal) &&
        !command.Contains("--wf-tcp-out=", StringComparison.Ordinal) &&
        !command.Contains("--wf-udp-out=", StringComparison.Ordinal);

    public string FormatReadableArguments(string command, int maxLength = 2000) =>
        Winws2ProfileComposer.FormatReadableArguments(command, maxLength);
}

public static class DpiEngineRegistry
{
    public static EngineKind DefaultKind => EngineKind.WinwsV2;

    public static IDpiEngine GetDefault() => WinwsV2Engine.Instance;

    public static IDpiEngine Get(EngineKind kind) => kind switch
    {
        EngineKind.WinwsV1 => WinwsV1Engine.Instance,
        _ => WinwsV2Engine.Instance
    };

    public static EngineKind NormalizeVersion(int version) =>
        version == (int)EngineKind.WinwsV1 ? EngineKind.WinwsV1 : EngineKind.WinwsV2;

    public static bool HasExecutable(EngineKind kind, string? baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory)) return false;
        var engine = Get(kind);
        var exePath = Path.Combine(baseDirectory, engine.ExecutableRelativePath);
        if (!File.Exists(exePath)) return false;
        if (kind == EngineKind.WinwsV2)
        {
            var luaLib = Path.Combine(baseDirectory, "bin", "lua", "zapret-lib.lua");
            return File.Exists(luaLib);
        }
        return true;
    }

    public static IDpiEngine ResolveForProfile(int? engineVersion, string? baseDirectory, bool allowV1Fallback = true)
    {
        if (engineVersion == (int)EngineKind.WinwsV1 && allowV1Fallback && HasExecutable(EngineKind.WinwsV1, baseDirectory))
            return WinwsV1Engine.Instance;
        return WinwsV2Engine.Instance;
    }

    public static EngineKind DetectEngine(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return EngineKind.WinwsV2;
        if (command.Contains("--lua-desync=", StringComparison.Ordinal) ||
            command.Contains("--lua-init=", StringComparison.Ordinal) ||
            command.Contains("--wf-tcp-out=", StringComparison.Ordinal) ||
            command.Contains("--wf-udp-out=", StringComparison.Ordinal))
            return EngineKind.WinwsV2;
        if (command.Contains("--dpi-desync=", StringComparison.Ordinal) ||
            command.Contains("--wf-tcp=", StringComparison.Ordinal) ||
            command.Contains("--wf-udp=", StringComparison.Ordinal))
            return EngineKind.WinwsV1;
        return EngineKind.WinwsV2;
    }
}
