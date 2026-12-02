using ReimaginedLauncher.HttpClients.Models;
using ReimaginedLauncher.Utilities;
using Xunit;

namespace ReimaginedLauncher.Tests;

public sealed class LobbyBridgeConfigServiceTests : IDisposable
{
    private readonly string _installDirectory = Path.Combine(
        Path.GetTempPath(),
        $"reimagined-lobby-bridge-tests-{Guid.NewGuid():N}");

    private string NormalConfigPath => Path.Combine(_installDirectory, "mods", "Reimagined", "d2rloader", "config", LobbyBridgeConfigService.ConfigFileName);
    private string LadderConfigPath => Path.Combine(_installDirectory, "mods", "ReimaginedLadder", "d2rloader", "config", LobbyBridgeConfigService.ConfigFileName);

    [Fact]
    public async Task DisablingTurnsOffRedirectAndBattleNetLobbyInNormalAndLadderMods()
    {
        InstallPlugin(Path.Combine(_installDirectory, "mods", "Reimagined", "d2rloader"));
        InstallPlugin(Path.Combine(_installDirectory, "mods", "ReimaginedLadder", "d2rloader"));
        Directory.CreateDirectory(Path.GetDirectoryName(NormalConfigPath)!);
        await File.WriteAllTextAsync(NormalConfigPath, "redirect = true\nlobby_mode = \"battlenet\"\napi_base_url = \"http://localhost:5000\"\n");

        Assert.True(await LobbyBridgeConfigService.DisableAsync(_installDirectory));

        var normalToml = await File.ReadAllTextAsync(NormalConfigPath);
        Assert.Contains("redirect = false", normalToml);
        Assert.Contains("lobby_mode = \"d2rloader\"", normalToml);

        var ladderToml = await File.ReadAllTextAsync(LadderConfigPath);
        Assert.Contains("redirect = false", ladderToml);
        Assert.Contains("lobby_mode = \"d2rloader\"", ladderToml);
    }

    [Fact]
    public async Task ConfiguringForLadderReEnablesRedirectAndSetsSelectedLobbyMode()
    {
        InstallPlugin(Path.Combine(_installDirectory, "mods", "ReimaginedLadder", "d2rloader"));
        Assert.True(await LobbyBridgeConfigService.DisableAsync(_installDirectory));

        await LobbyBridgeConfigService.ConfigureForLadderAsync(_installDirectory, LadderLoaderType.ReimaginedLoader);

        var ladderToml = await File.ReadAllTextAsync(LadderConfigPath);
        Assert.Contains("redirect = true", ladderToml);
        Assert.Contains("lobby_mode = \"battlenet\"", ladderToml);
    }

    [Fact]
    public async Task DisablingSucceedsWhenLobbyBridgeIsNotInstalled()
    {
        Assert.True(await LobbyBridgeConfigService.DisableAsync(_installDirectory));
        Assert.False(File.Exists(NormalConfigPath));
        Assert.False(File.Exists(LadderConfigPath));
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
