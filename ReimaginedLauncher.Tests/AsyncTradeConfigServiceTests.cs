using ReimaginedLauncher.Utilities;
using Xunit;

namespace ReimaginedLauncher.Tests;

public sealed class AsyncTradeConfigServiceTests : IDisposable
{
    private const string ApiBaseUrl = "https://api.d2r-reimagined.com";
    private const string LadderId = "c58af5f7-ef7d-4bcb-a2e6-c6ab962a0e54";

    private readonly string _installDirectory = Path.Combine(
        Path.GetTempPath(),
        $"reimagined-async-trade-tests-{Guid.NewGuid():N}");

    private string NormalLoaderRoot => Path.Combine(_installDirectory, "mods", "Reimagined", "d2rloader");
    private string LadderLoaderRoot => Path.Combine(_installDirectory, "mods", "ReimaginedLadder", "d2rloader");
    private string LadderRlRoot => Path.Combine(_installDirectory, "mods", "ReimaginedLadder", "rl");
    private static string ConfigPathIn(string loaderRoot) => Path.Combine(loaderRoot, "config", "async-trade.toml");

    [Theory]
    [InlineData(InstallationType.BattleNet, LaunchExperience.Ladder, true)]
    [InlineData(InstallationType.Steam, LaunchExperience.Ladder, true)]
    [InlineData(InstallationType.BattleNet, LaunchExperience.Online, false)]
    [InlineData(InstallationType.BattleNet, LaunchExperience.Offline, false)]
    [InlineData(InstallationType.D2RMM, LaunchExperience.Ladder, false)]
    public void EligibilityCoversNonD2RmmLadderLaunches(
        InstallationType type, LaunchExperience experience, bool expected)
    {
        Assert.Equal(expected, AsyncTradeConfigService.IsEligible(type, experience));
    }

    [Fact]
    public async Task EnablingWritesApiBaseUrlAndLadderIdForInstalledLadderRoots()
    {
        InstallPlugin(LadderLoaderRoot, AsyncTradeConfigService.PluginFileName);

        Assert.True(await AsyncTradeConfigService.EnableAsync(
            _installDirectory,
            new AsyncTradeLaunchSettings($"{ApiBaseUrl}/", LadderId),
            LaunchExperience.Ladder));

        var toml = await File.ReadAllTextAsync(ConfigPathIn(LadderLoaderRoot));
        Assert.Contains("disable_local = false", toml, StringComparison.Ordinal);
        Assert.Contains($"api_base_url = \"{ApiBaseUrl}\"", toml, StringComparison.Ordinal);
        Assert.Contains($"ladder_id = \"{LadderId}\"", toml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnablingAlsoSupportsNativeRlPluginLayout()
    {
        InstallPlugin(LadderRlRoot, $"{AsyncTradeConfigService.PluginId}.rlplugin.dll");

        Assert.True(await AsyncTradeConfigService.EnableAsync(
            _installDirectory,
            new AsyncTradeLaunchSettings("http://localhost:5000", LadderId),
            LaunchExperience.Ladder));

        var toml = await File.ReadAllTextAsync(ConfigPathIn(LadderRlRoot));
        Assert.Contains("disable_local = false", toml, StringComparison.Ordinal);
        Assert.Contains("api_base_url = \"http://localhost:5000\"", toml, StringComparison.Ordinal);
        Assert.Contains($"ladder_id = \"{LadderId}\"", toml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DisablingClearsLadderIdAndDisablesInBothModFolders()
    {
        InstallPlugin(NormalLoaderRoot, AsyncTradeConfigService.PluginFileName);
        InstallPlugin(LadderLoaderRoot, AsyncTradeConfigService.PluginFileName);
        await AsyncTradeConfigService.EnableAsync(
            _installDirectory, new AsyncTradeLaunchSettings(ApiBaseUrl, LadderId), LaunchExperience.Online);
        await AsyncTradeConfigService.EnableAsync(
            _installDirectory, new AsyncTradeLaunchSettings(ApiBaseUrl, LadderId), LaunchExperience.Ladder);

        Assert.True(await AsyncTradeConfigService.DisableAsync(_installDirectory));

        foreach (var root in new[] { NormalLoaderRoot, LadderLoaderRoot })
        {
            var toml = await File.ReadAllTextAsync(ConfigPathIn(root));
            Assert.Contains("disable_local = true", toml, StringComparison.Ordinal);
            Assert.Contains("ladder_id = \"\"", toml, StringComparison.Ordinal);
            Assert.DoesNotContain(LadderId, toml, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task EnablingPreservesUserSettings()
    {
        InstallPlugin(LadderLoaderRoot, AsyncTradeConfigService.PluginFileName);
        var configPath = ConfigPathIn(LadderLoaderRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        await File.WriteAllTextAsync(configPath,
            "stash_beam_enabled = false\nflash_window_on_open_shop = false\napi_base_url = \"http://localhost:5000\"\nladder_id = \"stale\"\n");

        Assert.True(await AsyncTradeConfigService.EnableAsync(
            _installDirectory, new AsyncTradeLaunchSettings(ApiBaseUrl, LadderId), LaunchExperience.Ladder));

        var toml = await File.ReadAllTextAsync(configPath);
        Assert.Contains("stash_beam_enabled = false", toml, StringComparison.Ordinal);
        Assert.Contains("flash_window_on_open_shop = false", toml, StringComparison.Ordinal);
        Assert.Contains($"api_base_url = \"{ApiBaseUrl}\"", toml, StringComparison.Ordinal);
        Assert.Contains($"ladder_id = \"{LadderId}\"", toml, StringComparison.Ordinal);
        Assert.DoesNotContain("localhost:5000", toml, StringComparison.Ordinal);
    }

    private static void InstallPlugin(string loaderRoot, string fileName)
    {
        var directory = Path.Combine(loaderRoot, "plugins");
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, fileName), [0x4D, 0x5A]);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_installDirectory))
            {
                Directory.Delete(_installDirectory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
