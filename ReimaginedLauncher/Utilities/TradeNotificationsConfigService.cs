using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ReimaginedLauncher.Utilities;

public sealed record TradeNotificationsLaunchSettings(string ApiBaseUrl, string AccessToken);
public static class TradeNotificationsConfigService
{
    public const string PluginId = "trade-notifications";
    public const string PluginFileName = "d2rl-trade-notifications.dll";

    private const string ManagedHeader =
        "# trade-notifications - launcher-managed settings.\n"
        + "#\n"
        + "# The Reimagined launcher rewrites enabled and api_base_url every launch,\n"
        + "# and always leaves access_token empty: account secrets come from\n"
        + "# <install>/reimagined-secrets/session.toml, outside mods/, so they are never\n"
        + "# shared with other players.\n"
        + "#\n"
        + "# Anything else you set here is preserved, and any setting\n"
        + "# left out uses the plugin's built-in default - including default_sender,\n"
        + "# max_queued_messages and the colour bytes.\n"
        + "\n";

    private static readonly D2RLoaderPluginPackage NormalPackage = new(PluginId, PluginFileName, ManagedHeader);
    private static readonly D2RLoaderPluginPackage LadderPackage = new(PluginId, PluginFileName, ManagedHeader, modName: ModInstallationPaths.LadderModName);
    public static bool IsEligible(InstallationType type, LaunchExperience experience)
    {
        return type != InstallationType.D2RMM
               && experience is LaunchExperience.Online or LaunchExperience.Ladder;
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
        TradeNotificationsLaunchSettings settings,
        LaunchExperience experience,
        CancellationToken cancellationToken = default,
        bool rlOnly = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (string.IsNullOrWhiteSpace(settings.ApiBaseUrl) || string.IsNullOrWhiteSpace(settings.AccessToken))
        {
            LaunchDiagnostics.Log("trade-notifications: refusing to enable without an API address and access token.");
            return false;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["enabled"] = "true",
            ["api_base_url"] = D2RLoaderPluginPackage.Quote(D2RLoaderPluginPackage.NormalizeBaseUrl(settings.ApiBaseUrl)),
            ["access_token"] = D2RLoaderPluginPackage.BlankSecret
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
            ["enabled"] = "false",
            ["access_token"] = D2RLoaderPluginPackage.BlankSecret
        };

        var normalDisabled = await NormalPackage.WriteAsync(installDirectory, values, requireInstalled: false, cancellationToken, rlOnly);
        var ladderDisabled = await LadderPackage.WriteAsync(installDirectory, values, requireInstalled: false, cancellationToken, rlOnly);
        return normalDisabled && ladderDisabled;
    }
}
