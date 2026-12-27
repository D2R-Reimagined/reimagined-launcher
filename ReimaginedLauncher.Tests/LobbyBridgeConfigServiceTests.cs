using ReimaginedLauncher.HttpClients.Models;
using ReimaginedLauncher.Utilities;
using Xunit;

namespace ReimaginedLauncher.Tests;

public sealed class LobbyBridgeConfigServiceTests : IDisposable
{
    private readonly string _installDirectory = Path.Combine(
        Path.GetTempPath(),
        $"reimagined-lobby-bridge-tests-{Guid.NewGuid():N}");

    private string LadderConfigPath => Path.Combine(_installDirectory, "mods", "ReimaginedLadder", "d2rloader", "config", LobbyBridgeConfigService.ConfigFileName);

    [Fact]
    public async Task ConfiguringForReimaginedLoaderSetsBattleNetLobbyMode()
    {
        InstallPlugin(Path.Combine(_installDirectory, "mods", "ReimaginedLadder", "d2rloader"));

        await LobbyBridgeConfigService.ConfigureForLadderAsync(_installDirectory, LadderLoaderType.ReimaginedLoader);

        var nativePath = Path.Combine(_installDirectory, "mods", "ReimaginedLadder", "rl", "config", LobbyBridgeConfigService.ConfigFileName);
        var ladderToml = await File.ReadAllTextAsync(nativePath);
        Assert.Contains("lobby_mode = \"battlenet\"", ladderToml);
        Assert.False(File.Exists(LadderConfigPath));
    }

    [Fact]
    public async Task ConfiguringForD2RLoaderReplacesAStaleLobbyModeAndKeepsOtherSettings()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LadderConfigPath)!);
        await File.WriteAllTextAsync(LadderConfigPath, "lobby_mode = \"battlenet\"\napi_base_url = \"http://localhost:5000\"\n");

        await LobbyBridgeConfigService.ConfigureForLadderAsync(_installDirectory, LadderLoaderType.D2RLoader);

        var ladderToml = await File.ReadAllTextAsync(LadderConfigPath);
        Assert.Contains("lobby_mode = \"d2rloader\"", ladderToml);
        Assert.DoesNotContain("battlenet", ladderToml);
        Assert.Contains("api_base_url = \"http://localhost:5000\"", ladderToml);
    }

    [Fact]
    public async Task ConfiguringDoesNothingWhenLobbyBridgeIsNotInstalled()
    {
        await LobbyBridgeConfigService.ConfigureForLadderAsync(_installDirectory, LadderLoaderType.ReimaginedLoader);

        Assert.False(File.Exists(LadderConfigPath));
    }

    [Fact]
    public async Task ConfiguringForReimaginedLoaderSetsBattleNetLobbyModeInNativeRlConfig()
    {
        var rlRoot = Path.Combine(_installDirectory, "mods", "ReimaginedLadder", "rl");
        var pluginsDirectory = Path.Combine(rlRoot, "plugins");
        Directory.CreateDirectory(pluginsDirectory);
        File.WriteAllBytes(Path.Combine(pluginsDirectory, LobbyBridgeConfigService.NativePluginFileName), [0x4D, 0x5A]);

        await LobbyBridgeConfigService.ConfigureForLadderAsync(_installDirectory, LadderLoaderType.ReimaginedLoader);

        var nativeToml = await File.ReadAllTextAsync(Path.Combine(rlRoot, "config", LobbyBridgeConfigService.ConfigFileName));
        Assert.Contains("lobby_mode = \"battlenet\"", nativeToml);
    }

    private static void InstallPlugin(string loaderRoot)
    {
        var pluginsDirectory = Path.Combine(loaderRoot, "plugins");
        Directory.CreateDirectory(pluginsDirectory);
        File.WriteAllBytes(Path.Combine(pluginsDirectory, LobbyBridgeConfigService.PluginFileName), [0x4D, 0x5A]);
    }

    public void Dispose()
    {
        if (Directory.Exists(_installDirectory))
        {
            Directory.Delete(_installDirectory, recursive: true);
        }
    }
}
