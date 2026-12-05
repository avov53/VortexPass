using VortexPass.Core.Models;

namespace VortexPass.Core.Services;

/// <summary>
/// Safely migrates saved profiles and local advisor caches from legacy winws v1
/// to winws2 (zapret2 + Lua), or selects safe winws v1 fallback when the v1 binary
/// is explicitly preserved on disk. Never emits winws v1 flags for winws2.
/// </summary>
public static class ProfileEngineMigration
{
    public static int Apply(AppSettings settings, string? baseDirectory, bool preferWinws2Upgrade = true)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var migratedCount = 0;
        var hasV1Binary = DpiEngineRegistry.HasExecutable(EngineKind.WinwsV1, baseDirectory);

        foreach (var profile in settings.SavedConnections)
        {
            if (MigrateProfile(profile, hasV1Binary, preferWinws2Upgrade))
                migratedCount++;
        }

        if (settings.LocalAdvisor.AppliedStrategy is not null &&
            (settings.LocalAdvisor.AppliedEngineVersion == (int)EngineKind.WinwsV1 ||
             settings.LocalAdvisor.AppliedProbeVersion < RouteProbePolicy.Version ||
             IsV1Strategy(settings.LocalAdvisor.AppliedStrategy)))
        {
            if (preferWinws2Upgrade || !hasV1Binary)
            {
                settings.LocalAdvisor.AppliedStrategy = null;
                settings.LocalAdvisor.AppliedProbeVersion = 0;
                settings.LocalAdvisor.AppliedEngineVersion = (int)EngineKind.WinwsV2;
            }
        }

        return migratedCount;
    }

    public static bool MigrateProfile(SavedConnectionProfile profile, bool hasV1Binary, bool preferWinws2Upgrade = true)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var hasLegacyStrategy = profile.Strategy is not null &&
                                (profile.ProbeVersion < RouteProbePolicy.Version ||
                                 profile.Strategy.EngineVersion == (int)EngineKind.WinwsV1 ||
                                 IsV1Strategy(profile.Strategy));

        var hasLegacyRoutes = profile.NetworkRoutes?.Values.Any(r =>
            r.ProbeVersion < RouteProbePolicy.Version || IsV1Strategy(r.Strategy)) == true;

        var isLegacyEngine = profile.EngineVersion == (int)EngineKind.WinwsV1 || hasLegacyStrategy || hasLegacyRoutes;

        if (!isLegacyEngine)
        {
            if (profile.EngineVersion != (int)EngineKind.WinwsV2)
                profile.EngineVersion = (int)EngineKind.WinwsV2;
            return false;
        }

        if (!preferWinws2Upgrade && hasV1Binary && profile.EngineVersion == (int)EngineKind.WinwsV1)
        {
            profile.RouteNeedsCheck = profile.RouteNeedsCheck || hasLegacyStrategy;
            return true;
        }

        profile.EngineVersion = (int)EngineKind.WinwsV2;
        if (hasLegacyStrategy || hasLegacyRoutes)
        {
            profile.Strategy = null;
            profile.ProbeVersion = 0;
            profile.StrategyNetworkKey = string.Empty;
            profile.YoutubeVerification = null;
            profile.RouteNeedsCheck = true;

            if (profile.NetworkRoutes is { Count: > 0 })
            {
                foreach (var staleKey in profile.NetworkRoutes
                    .Where(kv => kv.Value.ProbeVersion < RouteProbePolicy.Version || IsV1Strategy(kv.Value.Strategy))
                    .Select(kv => kv.Key)
                    .ToArray())
                {
                    profile.NetworkRoutes.Remove(staleKey);
                }
            }
        }

        return true;
    }

    public static EngineKind PrepareRuntimeForProfile(SavedConnectionProfile profile, string? baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var resolved = DpiEngineRegistry.ResolveForProfile(profile.EngineVersion, baseDirectory, allowV1Fallback: true);
        if (resolved.Kind == EngineKind.WinwsV1)
            return EngineKind.WinwsV1;

        profile.EngineVersion = (int)EngineKind.WinwsV2;
        if (profile.Strategy is not null &&
            (profile.ProbeVersion < RouteProbePolicy.Version ||
             profile.Strategy.EngineVersion == (int)EngineKind.WinwsV1 ||
             IsV1Strategy(profile.Strategy)))
        {
            profile.Strategy = null;
            profile.ProbeVersion = 0;
            profile.YoutubeVerification = null;
            profile.RouteNeedsCheck = true;
        }
        return EngineKind.WinwsV2;
    }

    public static bool IsV1Strategy(AdvisorStrategySpec? spec)
    {
        if (spec is null) return false;
        if (spec.EngineVersion == (int)EngineKind.WinwsV1) return true;
        static bool IsV1Block(string? block) => block?.StartsWith("catalog-v1-", StringComparison.Ordinal) == true;
        return IsV1Block(spec.YouTube) || IsV1Block(spec.Discord) || IsV1Block(spec.Roblox) || IsV1Block(spec.Telegram) ||
               spec.SiteStrategies?.Values.Any(IsV1Block) == true;
    }
}
