using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ReimaginedLauncher.Utilities;

public sealed record AsyncTradeLaunchSettings(string ApiBaseUrl, string? LadderId);

/// <summary>
/// Points the async-trade plugin at the active API and ladder for ladder launches.
/// </summary>
public static class AsyncTradeConfigService
{
    public const string PluginId = "async-trade";
    public const string PluginFileName = "d2rl-async-trade.dll";

    private const string ManagedHeader =
        "# async-trade - launcher-managed settings.\n"
        + "#\n"
        + "# The Reimagined launcher rewrites disable_local, api_base_url and ladder_id\n"
        + "# every launch. Account secrets come from <install>/reimagined-secrets/session.toml,\n"
        + "# outside mods/, so they are never shared with other players.\n"
        + "#\n"
        + "# Anything else you set here is preserved, and any setting\n"
        + "# left out uses the plugin's built-in default.\n"
        + "\n";

    private static readonly D2RLoaderPluginPackage NormalPackage = new(PluginId, PluginFileName, ManagedHeader);
    private static readonly D2RLoaderPluginPackage LadderPackage = new(PluginId, PluginFileName, ManagedHeader, modName: ModInstallationPaths.LadderModName);

    public static bool IsEligible(InstallationType type, LaunchExperience experience)
    {
        return type != InstallationType.D2RMM
               && experience == LaunchExperience.Ladder;
    }

    private static D2RLoaderPluginPackage PackageFor(LaunchExperience experience)
    {
        return experience == LaunchExperience.Ladder ? LadderPackage : NormalPackage;
    }

    public static bool IsPluginInstalled(string? installDirectory, LaunchExperience experience)
    {
        return PackageFor(experience).IsInstalled(installDirectory);
    }

    public static async Task<bool> EnableAsync(
        string? installDirectory,
        AsyncTradeLaunchSettings settings,
        LaunchExperience experience,
        CancellationToken cancellationToken = default,
        bool rlOnly = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (string.IsNullOrWhiteSpace(settings.ApiBaseUrl) || string.IsNullOrWhiteSpace(settings.LadderId))
        {
            LaunchDiagnostics.Log("async-trade: refusing to configure without an API address and ladder ID.");
            return false;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["disable_local"] = "false",
            ["api_base_url"] = D2RLoaderPluginPackage.Quote(D2RLoaderPluginPackage.NormalizeBaseUrl(settings.ApiBaseUrl)),
            ["ladder_id"] = D2RLoaderPluginPackage.Quote(settings.LadderId.Trim())
        };

        return await PackageFor(experience).WriteAsync(installDirectory, values, requireInstalled: true, cancellationToken, rlOnly);
    }

    public static async Task<bool> DisableAsync(
        string? installDirectory,
        CancellationToken cancellationToken = default,
        bool rlOnly = false)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["disable_local"] = "true",
            ["ladder_id"] = "\"\""
        };

        var normalDisabled = await NormalPackage.WriteAsync(installDirectory, values, requireInstalled: false, cancellationToken, rlOnly);
        var ladderDisabled = await LadderPackage.WriteAsync(installDirectory, values, requireInstalled: false, cancellationToken, rlOnly);
        return normalDisabled && ladderDisabled;
    }
}
