using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ReimaginedLauncher.HttpClients.Models;

namespace ReimaginedLauncher.Utilities;

/// <summary>
/// Keeps mods\ReimaginedLadder\d2rloader\config\lobby-bridge.toml aligned with
/// the selected ladder's runtime loader so switching between D2RLoader and
/// Reimagined Loader ladders never leaves a stale lobby_mode behind.
/// </summary>
public static class LobbyBridgeConfigService
{
    public const string PluginFileName = "d2rl-lobby-bridge.dll";
    public const string NativePluginFileName = "lobby-bridge.rlplugin.dll";
    public const string ConfigFileName = "lobby-bridge.toml";

    public static async Task ConfigureForLadderAsync(
        string? installDirectory,
        LadderLoaderType loaderType,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(installDirectory)) return;
        var modRoot = ModInstallationPaths.LadderModRoot(installDirectory);
        var mode = loaderType == LadderLoaderType.ReimaginedLoader ? "battlenet" : "d2rloader";
        var updatedAny = false;
        if (loaderType == LadderLoaderType.ReimaginedLoader)
        {
            var rlPluginPath = Path.Combine(modRoot, "rl", "plugins", NativePluginFileName);
            var rlConfigPath = Path.Combine(modRoot, "rl", "config", ConfigFileName);
            var legacyPluginPath = Path.Combine(modRoot, "d2rloader", "plugins", PluginFileName);
            var legacyConfigPath = Path.Combine(modRoot, "d2rloader", "config", ConfigFileName);
            if (File.Exists(rlPluginPath) || File.Exists(rlConfigPath) ||
                File.Exists(legacyPluginPath) || File.Exists(legacyConfigPath))
            {
                var original = File.Exists(rlConfigPath)
                    ? await File.ReadAllTextAsync(rlConfigPath, cancellationToken)
                    : null;
                var seed = original ?? (File.Exists(legacyConfigPath)
                    ? await File.ReadAllTextAsync(legacyConfigPath, cancellationToken)
                    : null);
                var updated = LocalD2rdsRigService.WithLobbyMode(seed, mode);
                if (!string.Equals(original, updated, StringComparison.Ordinal))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(rlConfigPath)!);
                    await File.WriteAllTextAsync(rlConfigPath, updated, new UTF8Encoding(false), cancellationToken);
                }
                updatedAny = true;
            }
            if (updatedAny)
                LaunchDiagnostics.Log($"lobby-bridge configured for {loaderType} (lobby_mode = \"{mode}\").");
            return;
        }

        foreach (var (loaderFolder, fileName) in new[] { ("d2rloader", PluginFileName), ("rl", NativePluginFileName) })
        {
            var pluginPath = Path.Combine(modRoot, loaderFolder, "plugins", fileName);
            var configPath = Path.Combine(modRoot, loaderFolder, "config", ConfigFileName);
            if (!File.Exists(pluginPath) && !File.Exists(configPath)) continue;

            var original = File.Exists(configPath)
                ? await File.ReadAllTextAsync(configPath, cancellationToken)
                : null;
            var updated = LocalD2rdsRigService.WithLobbyMode(original, mode);
            if (!string.Equals(original, updated, StringComparison.Ordinal))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
                await File.WriteAllTextAsync(configPath, updated, new UTF8Encoding(false), cancellationToken);
            }
            updatedAny = true;
        }
        if (updatedAny)
            LaunchDiagnostics.Log($"lobby-bridge configured for {loaderType} (lobby_mode = \"{mode}\").");
    }
}
