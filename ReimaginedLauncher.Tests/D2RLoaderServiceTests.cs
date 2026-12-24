using System.Text.Json;
using System.Security.Cryptography;
using ReimaginedLauncher.HttpClients.Models;
using ReimaginedLauncher.Utilities;
using Xunit;

namespace ReimaginedLauncher.Tests;

public sealed class D2RLoaderServiceTests : IDisposable
{
    private readonly string _installDirectory = Path.Combine(
        Path.GetTempPath(),
        $"reimagined-launcher-tests-{Guid.NewGuid():N}");

    [Fact]
    public void DiscoverReturnsMissingStateWhenLoaderIsAbsent()
    {
        Directory.CreateDirectory(_installDirectory);

        var inventory = D2RLoaderService.Discover(_installDirectory);

        Assert.False(inventory.IsInstalled);
        Assert.Empty(inventory.Extensions);
        Assert.Equal(Path.Combine(_installDirectory, "D2RLoader.exe"), inventory.LoaderPath);
    }

    [Fact]
    public void DiscoverSeparatesGlobalAndModExtensionsAndReadsPolicies()
    {
        File.WriteAllBytes(CreatePath("D2RLoader.exe"), [0]);
        File.WriteAllText(
            CreatePath("d2rloader", "config", "d2rloader.toml"),
            "allow_global_extensions = false\nallow_mod_extensions = true\n");
        File.WriteAllBytes(CreatePath("d2rloader", "plugins", "d2rl-author-fast-stash.dll"), [0]);
        File.WriteAllText(
            CreatePath("mods", "Reimagined", "d2rloader", "patches", "level-cap.json"),
            JsonSerializer.Serialize(new
            {
                version = 2,
                name = "Level Cap",
                author = "Dimentio",
                description = "Raises the level cap.",
                patches = new[] { new { op = "bytes" }, new { op = "bytes" } }
            }));

        var inventory = D2RLoaderService.Discover(_installDirectory);

        Assert.True(inventory.IsInstalled);
        Assert.False(inventory.AllowGlobalExtensions);
        Assert.True(inventory.AllowModExtensions);
        var plugin = Assert.Single(inventory.Plugins);
        Assert.Equal(D2RLoaderExtensionScope.Global, plugin.Scope);
        Assert.Equal("Author Fast Stash", plugin.Name);
        var patch = Assert.Single(inventory.Patches);
        Assert.Equal(D2RLoaderExtensionScope.Reimagined, patch.Scope);
        Assert.Equal("Level Cap", patch.Name);
        Assert.Equal(2, patch.PatchCount);
        Assert.Equal("Dimentio", patch.Author);
        Assert.True(patch.HasAuthor);
        Assert.False(plugin.HasAuthor);
    }

    [Theory]
    [InlineData("d2rl-death-tracker.dll", "Death Tracker")]
    [InlineData("d2rl-kill-tracker.dll", "Kill Tracker")]
    [InlineData("d2rl-server-saves.dll", "Server Saves")]
    [InlineData("D2RL-chat-relay.dll", "Chat Relay")]
    [InlineData("d2rl-maps.dll", "Maps")]
    [InlineData("custom-plugin.dll", "Custom Plugin")]
    [InlineData("charm-inv.rlplugin.dll", "Charm Inv")]
    public void DiscoverPreservesFullPluginNameWithoutMetadata(string fileName, string expectedName)
    {
        File.WriteAllBytes(CreatePath("D2RLoader.exe"), [0]);
        File.WriteAllBytes(CreatePath("mods", "Reimagined", "d2rloader", "plugins", fileName), [0]);

        var plugin = Assert.Single(D2RLoaderService.Discover(_installDirectory).Plugins);

        Assert.Equal(expectedName, plugin.Name);
    }

    [Fact]
    public async Task ReimaginedHostOnlyInstallDiscoversAndAppliesLadderPolicyAcrossRlAndD2RLoader()
    {
        File.WriteAllBytes(CreatePath("ReimaginedHost.exe"), [0]);
        File.WriteAllText(
            CreatePath("rl", "config", "rl.toml"),
            "[rl.advanced]\nallow_global_extensions = false\nallow_mod_extensions = true\n");
        var requiredNative = CreatePath("mods", "ReimaginedLadder", "rl", "plugins", "charm-inv.rlplugin.dll");
        var optionalNative = CreatePath("mods", "ReimaginedLadder", "rl", "plugins", "optional.rlplugin.dll");
        var globalRlPlugin = CreatePath("rl", "plugins", "global-native.rlplugin.dll");
        var globalLegacyPlugin = CreatePath("d2rloader", "plugins", "global-legacy.dll");
        File.WriteAllBytes(requiredNative, [1, 2, 3]);
        File.WriteAllBytes(optionalNative, [4, 5, 6]);
        File.WriteAllBytes(globalRlPlugin, [7, 8, 9]);
        File.WriteAllBytes(globalLegacyPlugin, [10, 11, 12]);

        Assert.False(D2RLoaderService.IsInstalled(_installDirectory));
        Assert.True(D2RLoaderService.HasAnyLoaderInstalled(_installDirectory));

        var inventory = D2RLoaderService.Discover(_installDirectory, LaunchExperience.Ladder);
        Assert.False(inventory.IsInstalled);
        Assert.False(inventory.AllowGlobalExtensions);
        Assert.True(inventory.AllowModExtensions);
        Assert.Contains(inventory.Plugins, p => p.FileName == "charm-inv.rlplugin.dll" && p.Name == "Charm Inv" && p.Scope == D2RLoaderExtensionScope.Reimagined);
        Assert.Contains(inventory.Plugins, p => p.FileName == "global-native.rlplugin.dll" && p.Scope == D2RLoaderExtensionScope.Global);

        var disabledGlobals = D2RLoaderService.DisableGlobalExtensionsForLadder(_installDirectory);
        Assert.Equal(2, disabledGlobals);
        Assert.False(File.Exists(globalRlPlugin));
        Assert.False(File.Exists(globalLegacyPlugin));
        Assert.True(File.Exists(CreatePath("rl", "ladder-disabled", "plugins", "global-native.rlplugin.dll")));
        Assert.True(File.Exists(CreatePath("d2rloader", "ladder-disabled", "plugins", "global-legacy.dll")));
        Assert.False(File.Exists(CreatePath("d2rloader", "ladder-disabled", "plugins", "global-native.rlplugin.dll")));

        var requiredApproval = new LadderExtensionApproval(
            Guid.NewGuid(),
            "Charm Inv",
            "charm-inv.rlplugin.dll",
            ComputeSha256(requiredNative),
            D2RLoaderExtensionKind.Plugin,
            IsRequired: true);
        var optionalApproval = new LadderExtensionApproval(
            Guid.NewGuid(),
            "Optional Native",
            "optional.rlplugin.dll",
            ComputeSha256(optionalNative),
            D2RLoaderExtensionKind.Plugin,
            IsRequired: false);

        var result = await D2RLoaderService.ApplyLadderPolicyAsync(
            _installDirectory,
            [requiredApproval, optionalApproval],
            new HashSet<Guid>());

        Assert.True(File.Exists(requiredNative));
        Assert.False(File.Exists(optionalNative));
        Assert.True(File.Exists(CreatePath("mods", "ReimaginedLadder", "rl", "ladder-disabled", "plugins", "optional.rlplugin.dll")));
        Assert.False(File.Exists(CreatePath("mods", "ReimaginedLadder", "d2rloader", "ladder-disabled", "plugins", "optional.rlplugin.dll")));
        Assert.Single(result.UnselectedMoved);

        var preview = await D2RLoaderService.PreviewLadderPolicyAsync(_installDirectory, [requiredApproval, optionalApproval]);
        Assert.Contains(preview.ApprovedExtensions, s => s.Approval.Id == optionalApproval.Id && s.IsInstalled && s.IsLadderDisabled);

        var modExtensions = D2RLoaderService.DiscoverLadderModExtensions(Path.Combine(_installDirectory, "mods", "ReimaginedLadder"));
        Assert.Contains(modExtensions, e => e.FileName == "charm-inv.rlplugin.dll" && !e.IsLadderDisabled);
        Assert.Contains(modExtensions, e => e.FileName == "optional.rlplugin.dll" && e.IsLadderDisabled);

        var restored = D2RLoaderService.RestoreLadderDisabledExtensions(_installDirectory, LaunchExperience.Ladder);
        Assert.Equal(3, restored);
        Assert.True(File.Exists(globalRlPlugin));
        Assert.True(File.Exists(globalLegacyPlugin));
        Assert.True(File.Exists(optionalNative));
    }

    [Fact]
    public void LaunchSettingsUpdateExistingRlTomlAlongsideD2RLoaderToml()
    {
        var rlToml = CreatePath("rl", "config", "rl.toml");
        File.WriteAllText(rlToml, "[rl]\ndefault_mod = \"OldMod\"\nshow_tcpip_button = false\n");

        D2RLoaderService.SetDefaultMod(_installDirectory, LaunchExperience.Ladder);
        D2RLoaderService.EnableExtensionDetailLogs(_installDirectory);

        var updatedRl = File.ReadAllText(rlToml);
        Assert.Contains("[rl]", updatedRl);
        Assert.Contains("default_mod = \"ReimaginedLadder\"", updatedRl);
        Assert.Contains("show_tcpip_button = true", updatedRl);
        Assert.Contains("[rl.developer.logs]", updatedRl);
        Assert.Contains("enabled = true", updatedRl);
        Assert.Contains("extension_details = true", updatedRl);
        Assert.DoesNotContain("[d2rloader]", updatedRl);

        var updatedLegacy = File.ReadAllText(Path.Combine(_installDirectory, "d2rloader", "config", "d2rloader.toml"));
        Assert.Contains("[d2rloader]", updatedLegacy);
        Assert.Contains("default_mod = \"ReimaginedLadder\"", updatedLegacy);
    }

    [Fact]
    public async Task ReimaginedLoaderSetDefaultModAndRlOnlyPackageWritesSkipD2RLoaderFolder()
    {
        D2RLoaderService.SetDefaultMod(_installDirectory, LaunchExperience.Ladder, LadderLoaderType.ReimaginedLoader);

        var rlToml = File.ReadAllText(Path.Combine(_installDirectory, "rl", "config", "rl.toml"));
        Assert.Contains("[rl]", rlToml);
        Assert.Contains("default_mod = \"ReimaginedLadder\"", rlToml);
        Assert.False(File.Exists(Path.Combine(_installDirectory, "d2rloader", "config", "d2rloader.toml")));

        // Legacy plugin DLL in d2rloader/plugins + legacy config in d2rloader/config:
        // rlOnly writes strictly to rl/config/ while seeding read-only from d2rloader/config/.
        var legacyDll = CreatePath("mods", "ReimaginedLadder", "d2rloader", "plugins", "d2rl-async-trade.dll");
        File.WriteAllBytes(legacyDll, [0x4D, 0x5A]);
        var legacyCfg = CreatePath("mods", "ReimaginedLadder", "d2rloader", "config", "async-trade.toml");
        File.WriteAllText(legacyCfg, "custom_flag = true\nladder_id = \"old\"\n");

        var package = new D2RLoaderPluginPackage(
            "async-trade",
            "d2rl-async-trade.dll",
            "# header\n",
            modName: ModInstallationPaths.LadderModName);
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["api_base_url"] = "\"https://api.example\"",
            ["ladder_id"] = "\"new-ladder\""
        };
        Assert.True(await package.WriteAsync(_installDirectory, values, requireInstalled: true, CancellationToken.None, rlOnly: true));

        var rlCfg = File.ReadAllText(Path.Combine(_installDirectory, "mods", "ReimaginedLadder", "rl", "config", "async-trade.toml"));
        Assert.Contains("custom_flag = true", rlCfg);
        Assert.Contains("ladder_id = \"new-ladder\"", rlCfg);
        Assert.Contains("api_base_url = \"https://api.example\"", rlCfg);

        // Legacy d2rloader/config file was not mutated.
        Assert.Equal("custom_flag = true\nladder_id = \"old\"\n", File.ReadAllText(legacyCfg));
    }

    [Fact]
    public void DiscoverReportsInvalidPatchWithoutExecutingOrFailingInventory()
    {
        File.WriteAllBytes(CreatePath("D2RLoader.exe"), [0]);
        File.WriteAllText(CreatePath("d2rloader", "patches", "broken.json"), "not-json");

        var patch = Assert.Single(D2RLoaderService.Discover(_installDirectory).Patches);

        Assert.NotNull(patch.Error);
        Assert.Contains("Could not read manifest", patch.Error);
    }

    [Fact]
    public void OnlineLaunchParametersOmitOfflineOnlyOptions()
    {
        var profile = new InstallationProfile
        {
            LaunchExperience = LaunchExperience.Online,
            EnableRespec = true,
            ResetOfflineMaps = true,
            PlayersCount = 8,
            CustomMapSeedEnabled = true,
            CustomMapSeed = 123,
            WindowedMode = true,
            NoSound = true
        };

        var parameters = GameLauncherService.BuildLaunchParameters(profile);

        Assert.Equal("-mod Reimagined -txt -w -nosound", parameters);
    }

    [Fact]
    public void OfflineLaunchParametersRetainOfflineOptions()
    {
        var profile = new InstallationProfile
        {
            LaunchExperience = LaunchExperience.Offline,
            EnableRespec = true,
            ResetOfflineMaps = true,
            PlayersCount = 3,
            CustomMapSeedEnabled = true,
            CustomMapSeed = 456
        };

        var parameters = GameLauncherService.BuildLaunchParameters(profile);

        Assert.DoesNotContain("-w", parameters);
        Assert.Contains("-enablerespec", parameters);
        Assert.Contains("-resetofflinemaps", parameters);
        Assert.Contains("-players 3", parameters);
        Assert.Contains("-seed 456", parameters);
    }

    [Fact]
    public void LadderLaunchParametersRequireFreshMapsAndOmitOtherOfflineOptions()
    {
        var profile = new InstallationProfile
        {
            LaunchExperience = LaunchExperience.Ladder,
            EnableRespec = true,
            ResetOfflineMaps = false,
            PlayersCount = 8,
            CustomMapSeedEnabled = true,
            CustomMapSeed = 123,
            NoSound = true
        };

        var parameters = GameLauncherService.BuildLaunchParameters(profile);

        Assert.Equal("-mod ReimaginedLadder -txt -resetofflinemaps -nosound", parameters);
    }

    [Fact]
    public async Task LadderPolicyKeepsSelectedApprovedExtensionsAndRestoresMovedFiles()
    {
        File.WriteAllBytes(CreatePath("D2RLoader.exe"), [0]);
        var approvedPluginPath = CreatePath("mods", "ReimaginedLadder", "d2rloader", "plugins", "approved.dll");
        var unapprovedPluginPath = CreatePath("d2rloader", "plugins", "unapproved.dll");
        var approvedPatchPath = CreatePath("mods", "ReimaginedLadder", "d2rloader", "patches", "approved.json");
        File.WriteAllBytes(approvedPluginPath, [1, 2, 3]);
        File.WriteAllBytes(unapprovedPluginPath, [4, 5, 6]);
        File.WriteAllText(approvedPatchPath, "{\"name\":\"Approved Patch\",\"patches\":[]}");

        var pluginApprovalId = Guid.NewGuid();
        var patchApprovalId = Guid.NewGuid();
        var approvals = new[]
        {
            new LadderExtensionApproval(
                pluginApprovalId,
                "Approved Plugin",
                "approved.dll",
                ComputeSha256(approvedPluginPath),
                D2RLoaderExtensionKind.Plugin),
            new LadderExtensionApproval(
                patchApprovalId,
                "Approved Patch",
                "approved.json",
                ComputeSha256(approvedPatchPath),
                D2RLoaderExtensionKind.Patch),
            new LadderExtensionApproval(
                Guid.NewGuid(),
                "Wrong Hash Plugin",
                "unapproved.dll",
                new string('0', 64),
                D2RLoaderExtensionKind.Plugin)
        };

        var result = await D2RLoaderService.ApplyLadderPolicyAsync(
            _installDirectory,
            approvals,
            new HashSet<Guid> { pluginApprovalId });

        Assert.True(File.Exists(approvedPluginPath));
        Assert.False(File.Exists(unapprovedPluginPath));
        Assert.False(File.Exists(approvedPatchPath));
        Assert.True(File.Exists(CreatePath("d2rloader", "ladder-disabled", "plugins", "unapproved.dll")));
        Assert.True(File.Exists(CreatePath(
            "mods", "ReimaginedLadder", "d2rloader", "ladder-disabled", "patches", "approved.json")));
        Assert.Single(result.UnapprovedMoved);
        Assert.Single(result.UnselectedMoved);

        var preview = await D2RLoaderService.PreviewLadderPolicyAsync(_installDirectory, approvals);
        Assert.Contains(preview.ApprovedExtensions, state =>
            state.Approval.Id == patchApprovalId && state.IsInstalled && state.IsLadderDisabled);

        var restored = D2RLoaderService.RestoreLadderDisabledExtensions(_installDirectory, LaunchExperience.Ladder);

        Assert.Equal(2, restored);
        Assert.True(File.Exists(unapprovedPluginPath));
        Assert.True(File.Exists(approvedPatchPath));
    }

    [Fact]
    public async Task GlobalExtensionsAreNeverApprovedForLadderAndRestoreWhenSwitchingToNonLadder()
    {
        File.WriteAllBytes(CreatePath("D2RLoader.exe"), [0]);
        var globalPluginPath = CreatePath("d2rloader", "plugins", "approved.dll");
        var globalPatchPath = CreatePath("d2rloader", "patches", "global-patch.json");
        var modPluginPath = CreatePath("mods", "Reimagined", "d2rloader", "plugins", "approved.dll");
        File.WriteAllBytes(globalPluginPath, [1, 2, 3]);
        File.WriteAllText(globalPatchPath, "{\"name\":\"Global Patch\",\"patches\":[]}");
        File.WriteAllBytes(modPluginPath, [1, 2, 3]);

        var disabledCount = D2RLoaderService.DisableGlobalExtensionsForLadder(_installDirectory);
        Assert.Equal(2, disabledCount);
        Assert.False(File.Exists(globalPluginPath));
        Assert.False(File.Exists(globalPatchPath));
        Assert.True(File.Exists(CreatePath("d2rloader", "ladder-disabled", "plugins", "approved.dll")));
        Assert.True(File.Exists(CreatePath("d2rloader", "ladder-disabled", "patches", "global-patch.json")));

        var restoredCount = D2RLoaderService.RestoreLadderDisabledExtensions(_installDirectory, LaunchExperience.Online);
        Assert.Equal(2, restoredCount);
        Assert.True(File.Exists(globalPluginPath));
        Assert.True(File.Exists(globalPatchPath));

        var inventory = D2RLoaderService.Discover(_installDirectory, LaunchExperience.Online, includeManualDisabled: true);
        Assert.Contains(inventory.Plugins, p => p.Scope == D2RLoaderExtensionScope.Global && p.FileName == "approved.dll" && p.IsEnabled);
        Assert.Contains(inventory.Patches, p => p.Scope == D2RLoaderExtensionScope.Global && p.FileName == "global-patch.json" && p.IsEnabled);

        // Even if a global plugin has the exact SHA-256 of a Ladder approval, Ladder policy moves it to ladder-disabled.
        var approval = new LadderExtensionApproval(
            Guid.NewGuid(),
            "Approved Plugin",
            "approved.dll",
            ComputeSha256(globalPluginPath),
            D2RLoaderExtensionKind.Plugin);
        var result = await D2RLoaderService.ApplyLadderPolicyAsync(
            _installDirectory,
            [approval],
            new HashSet<Guid> { approval.Id });
        Assert.False(File.Exists(globalPluginPath));
        Assert.Equal(2, result.UnapprovedMoved.Count);
    }

    [Fact]
    public async Task LadderPolicyKeepsARequiredExtensionWhenItIsNotSelected()
    {
        File.WriteAllBytes(CreatePath("D2RLoader.exe"), [0]);
        var requiredPluginPath = CreatePath("mods", "ReimaginedLadder", "d2rloader", "plugins", "required.dll");
        File.WriteAllBytes(requiredPluginPath, [1, 2, 3]);
        var approval = new LadderExtensionApproval(
            Guid.NewGuid(),
            "Required Plugin",
            "required.dll",
            ComputeSha256(requiredPluginPath),
            D2RLoaderExtensionKind.Plugin,
            IsRequired: true);

        var result = await D2RLoaderService.ApplyLadderPolicyAsync(
            _installDirectory,
            [approval],
            new HashSet<Guid>());

        Assert.True(File.Exists(requiredPluginPath));
        Assert.Empty(result.UnselectedMoved);
    }

    [Fact]
    public async Task LadderPolicyRejectsLaunchWhenARequiredExtensionIsMissing()
    {
        File.WriteAllBytes(CreatePath("D2RLoader.exe"), [0]);
        var approval = new LadderExtensionApproval(
            Guid.NewGuid(),
            "Required Plugin",
            "required.dll",
            new string('0', 64),
            D2RLoaderExtensionKind.Plugin,
            IsRequired: true);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            D2RLoaderService.ApplyLadderPolicyAsync(
                _installDirectory,
                [approval],
                new HashSet<Guid>()));

        Assert.Contains("Required Plugin", exception.Message);
    }

    [Fact]
    public void LadderPolicyRestoresDisabledGlobalExtensionEvenWhenActiveInModScope()
    {
        File.WriteAllBytes(CreatePath("D2RLoader.exe"), [0]);
        var disabledPluginPath = CreatePath(
            "d2rloader", "ladder-disabled", "plugins", "Controller QOL Updates.dll");
        var activeModPluginPath = CreatePath(
            "mods", "Reimagined", "d2rloader", "plugins", "Controller QOL Updates.dll");
        File.WriteAllBytes(disabledPluginPath, [1, 2, 3]);
        File.WriteAllBytes(activeModPluginPath, [1, 2, 3]);

        var restored = D2RLoaderService.RestoreLadderDisabledExtensions(_installDirectory);

        Assert.Equal(1, restored);
        Assert.False(File.Exists(disabledPluginPath));
        Assert.True(File.Exists(activeModPluginPath));
        Assert.True(File.Exists(CreatePath("d2rloader", "plugins", "Controller QOL Updates.dll")));
    }

    [Fact]
    public void LadderPolicyDoesNotRestoreADisabledExtensionWhenItIsActiveInTheSameScope()
    {
        File.WriteAllBytes(CreatePath("D2RLoader.exe"), [0]);
        var disabledPluginPath = CreatePath(
            "d2rloader", "ladder-disabled", "plugins", "d2rl-server-saves.dll");
        var activePluginPath = CreatePath(
            "d2rloader", "plugins", "d2rl-server-saves.dll");
        File.WriteAllBytes(disabledPluginPath, [1, 2, 3]);
        File.WriteAllBytes(activePluginPath, [1, 2, 3]);

        var restored = D2RLoaderService.RestoreLadderDisabledExtensions(_installDirectory);

        Assert.Equal(0, restored);
        Assert.True(File.Exists(disabledPluginPath));
        Assert.True(File.Exists(activePluginPath));
    }

    [Fact]
    public async Task LadderPolicyReplacesAStaleDisabledCopyWithTheActiveExtension()
    {
        File.WriteAllBytes(CreatePath("D2RLoader.exe"), [0]);
        var activePluginPath = CreatePath("d2rloader", "plugins", "d2rl-server-saves.dll");
        var disabledPluginPath = CreatePath(
            "d2rloader", "ladder-disabled", "plugins", "d2rl-server-saves.dll");
        File.WriteAllBytes(activePluginPath, [1, 2, 3]);
        File.WriteAllBytes(disabledPluginPath, [4, 5, 6]);

        var result = await D2RLoaderService.ApplyLadderPolicyAsync(
            _installDirectory,
            [],
            new HashSet<Guid>());

        Assert.False(File.Exists(activePluginPath));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(disabledPluginPath));
        Assert.Single(result.UnapprovedMoved);
    }

    [Fact]
    public void DiscoverAndCanUseOnlineExperienceSupportReimaginedLoaderWithoutD2RLoader()
    {
        File.WriteAllBytes(CreatePath("D2R.exe"), [0x4D, 0x5A]);
        foreach (var fileName in LocalD2rdsRigService.ReimaginedLoaderFiles)
            File.WriteAllBytes(CreatePath(fileName), [0x4D, 0x5A]);
        File.WriteAllBytes(CreatePath("ReimaginedHost.rlpk"), new byte[LocalD2rdsRigService.PackedHostMinimumBytes]);
        File.WriteAllBytes(CreatePath("mods", "Reimagined", "rl", "plugins", "charm-inv.rlplugin.dll"), [0]);

        var profile = new InstallationProfile
        {
            InstallDirectory = _installDirectory,
            LaunchExperience = LaunchExperience.Online
        };

        var inventory = D2RLoaderService.Discover(_installDirectory, LaunchExperience.Online);
        Assert.False(inventory.IsInstalled);
        Assert.True(inventory.HasReimaginedLoader);
        Assert.True(inventory.HasAnyLoader);
        Assert.Equal(Path.Combine(_installDirectory, "mods", "Reimagined", "rl"), inventory.PreferredModRoot);
        Assert.True(inventory.UsesReimaginedSettings);
        Assert.True(D2RLoaderService.CanUseOnlineExperience(profile, out var reason), reason);
        Assert.True(GameLauncherService.ShouldUseReimaginedLoader(profile, HttpClients.Models.LadderLoaderType.D2RLoader));
        Assert.False(D2RLoaderInstallerService.ShouldPromptForInstall(_installDirectory, LaunchExperience.Online));
    }

    [Fact]
    public void InstallPathContainingRlSegmentAndSideBySideInstallsStayIsolatedCleanly()
    {
        var nestedDir = Path.Combine(_installDirectory, "rl", "GameInstall");
        Directory.CreateDirectory(nestedDir);
        File.WriteAllBytes(Path.Combine(nestedDir, "D2R.exe"), [0x4D, 0x5A]);
        File.WriteAllBytes(Path.Combine(nestedDir, "D2RLoader.exe"), [0x4D, 0x5A]);

        string PathInNested(params string[] parts)
        {
            var full = parts.Aggregate(nestedDir, Path.Combine);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            return full;
        }

        File.WriteAllBytes(PathInNested("d2rloader", "plugins", "legacy.dll"), [0]);
        File.WriteAllText(PathInNested("rl", "config", "rl.toml"), "[d2rloader.extensions]\nallow_global = false\nallow_mod = false\n");
        File.WriteAllText(PathInNested("d2rloader", "config", "d2rloader.toml"), "[d2rloader.extensions]\nallow_global = true\nallow_mod = true\n");
        File.WriteAllText(PathInNested("mods", "Reimagined", "rl", "patches", "shared.json"), "{}");
        File.WriteAllText(PathInNested("mods", "Reimagined", "d2rloader", "patches", "shared.json"), "{}");

        var d2rLoaderOnly = D2RLoaderService.Discover(nestedDir, LaunchExperience.Online);
        Assert.Equal(Path.Combine(nestedDir, "mods", "Reimagined", "d2rloader"), d2rLoaderOnly.PreferredModRoot);
        Assert.True(d2rLoaderOnly.AllowGlobalExtensions);
        Assert.True(d2rLoaderOnly.AllowModExtensions);
        Assert.False(d2rLoaderOnly.UsesReimaginedSettings);
        Assert.Single(d2rLoaderOnly.Patches);

        foreach (var fileName in LocalD2rdsRigService.ReimaginedLoaderFiles)
            File.WriteAllBytes(PathInNested(fileName), [0x4D, 0x5A]);
        File.WriteAllBytes(PathInNested("ReimaginedHost.rlpk"), new byte[LocalD2rdsRigService.PackedHostMinimumBytes]);

        var sideBySideOnline = D2RLoaderService.Discover(nestedDir, LaunchExperience.Online);
        Assert.Equal(Path.Combine(nestedDir, "mods", "Reimagined", "d2rloader"), sideBySideOnline.PreferredModRoot);
        Assert.Equal(2, sideBySideOnline.Patches.Count);
        Assert.All(sideBySideOnline.Patches, patch => Assert.False(patch.HasToggleConflict));

        var onlineProfile = new InstallationProfile
        {
            InstallDirectory = nestedDir,
            LaunchExperience = LaunchExperience.Online
        };
        Assert.False(GameLauncherService.ShouldUseReimaginedLoader(onlineProfile, HttpClients.Models.LadderLoaderType.D2RLoader));
    }

    [Fact]
    public void D2RLoaderLadderDoesNotPassWhenOnlyReimaginedHostIsPresent()
    {
        File.WriteAllBytes(CreatePath("D2R.exe"), [0x4D, 0x5A]);
        foreach (var fileName in LocalD2rdsRigService.ReimaginedLoaderFiles)
            File.WriteAllBytes(CreatePath(fileName), [0x4D, 0x5A]);
        File.WriteAllBytes(CreatePath("ReimaginedHost.rlpk"), new byte[LocalD2rdsRigService.PackedHostMinimumBytes]);

        var profile = new InstallationProfile
        {
            InstallDirectory = _installDirectory,
            LaunchExperience = LaunchExperience.Ladder
        };
        Assert.False(GameLauncherService.ShouldUseReimaginedLoader(profile, HttpClients.Models.LadderLoaderType.D2RLoader));
        Assert.False(GameLauncherService.CanUseD2RLoaderBinary(profile, out var reason));
        Assert.Equal("D2RLoader.exe was not found beside D2R.exe.", reason);
    }

    private static string ComputeSha256(string path)
    {
        return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    }

    private string CreatePath(params string[] parts)
    {
        var path = parts.Aggregate(_installDirectory, Path.Combine);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(_installDirectory))
        {
            Directory.Delete(_installDirectory, recursive: true);
        }
    }
}
