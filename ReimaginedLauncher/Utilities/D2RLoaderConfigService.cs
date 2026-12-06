using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ReimaginedLauncher.HttpClients.Models;

namespace ReimaginedLauncher.Utilities;

internal sealed record ExtensionConfigTarget(string Root, string? File);

internal static class D2RLoaderConfigService
{
    // Plugins and configs that are launcher-managed, server-only, or have no
    // user-facing settings and cannot be edited through the launcher in any mode:
    private static readonly HashSet<string> NonEditableConfigStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "ANNOUNCEMENTS",
        "AREALEVELDISPLAY",
        "CORRUPTIONMARKER",
        "DEATHTRACKER",
        "GLOBALCHAT",
        "HARDCOREDEATHS",
        "MONSTERAI",
        "REIMAGINEDFEEDBACK",
        "REIMAGINEDONLINECOUNT",
        "ONLINECOUNT",
        "SUPPORTERMTX",
        "SUPPORTERPORTALS",
        "TRADENOTIFICATIONS",
        "TRADEPRICECHECK",
        "SERVERSAVES",
        "LOBBYBRIDGE",
        "CHATRELAY",
        "D2RDS",
        "MOD",
        "RL"
    };

    // Additional gameplay-rule plugins whose settings are locked on Ladder launches
    // so every player plays by the same rules:
    // - Reimagined Maps (maps)
    // - Auto Waypoint (auto-waypoint)
    // - Identify On Click, Bind And Summon, Charm Inventory, Left Click Auras, Tethered Summons, Shared Shrines
    private static readonly HashSet<string> LockedLadderStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "MAPS",
        "AUTOWAYPOINT",
        "IDENTIFYONCLICK",
        "BINDANDSUMMON",
        "CHARMINV",
        "CHARMINVENTORY",
        "CELESTIALRAYONELEFTCLICKAURAS",
        "LEFTCLICKAURAS",
        "AURALEFTSKILL",
        "TETHEREDSUMMONS",
        "SHAREDSHRINES"
    };

    private static readonly IReadOnlyDictionary<string, string> ConfigStemAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["CONTROLLERQOLUPDATES"] = "CONTROLLERQOL",
            ["PROJECTILEPERFORMANCEOPTIMIZER"] = "PROJECTILEPERF"
        };

    internal static bool IsNonEditableExtension(string fileName)
    {
        var stem = Normalize(Path.GetFileNameWithoutExtension(fileName));
        return NonEditableConfigStems.Contains(stem);
    }

    internal static bool IsNonEditableConfigPath(string path)
    {
        var stem = Normalize(Path.GetFileNameWithoutExtension(path));
        return NonEditableConfigStems.Contains(stem);
    }

    internal static bool IsLockedLadderExtension(
        string fileName,
        D2RLoaderExtensionKind kind = D2RLoaderExtensionKind.Plugin,
        LadderBundleResponse? activeBundle = null)
    {
        if (kind == D2RLoaderExtensionKind.Patch)
        {
            return true;
        }

        var stem = Normalize(Path.GetFileNameWithoutExtension(fileName));
        if (NonEditableConfigStems.Contains(stem) || LockedLadderStems.Contains(stem))
        {
            return true;
        }

        if (activeBundle is null)
        {
            return false;
        }

        return activeBundle.Files.Any(file =>
            !LadderRuntimeFileService.IsPlayerFilterPath(file.TargetPath)
            && IsSignedModConfigPath(file.TargetPath)
            && Normalize(Path.GetFileNameWithoutExtension(file.FileName)) == stem);
    }

    internal static bool IsLockedLadderConfigPath(string path, LadderBundleResponse? activeBundle = null)
    {
        var stem = Normalize(Path.GetFileNameWithoutExtension(path));
        if (NonEditableConfigStems.Contains(stem) || LockedLadderStems.Contains(stem))
        {
            return true;
        }

        if (activeBundle is null)
        {
            return false;
        }

        var fileName = Path.GetFileName(path);
        return activeBundle.Files.Any(file =>
            !LadderRuntimeFileService.IsPlayerFilterPath(file.TargetPath)
            && IsSignedModConfigPath(file.TargetPath)
            && (string.Equals(file.FileName, fileName, StringComparison.OrdinalIgnoreCase)
                || Normalize(Path.GetFileNameWithoutExtension(file.FileName)) == stem));
    }

    private static bool IsSignedModConfigPath(string targetPath)
    {
        var signed = ModInstallationPaths.ToSignedPath(targetPath);
        return signed.StartsWith("mods/Reimagined/d2rloader/config/", StringComparison.OrdinalIgnoreCase)
               || signed.StartsWith("mods/Reimagined/rl/config/", StringComparison.OrdinalIgnoreCase);
    }

    internal static InstallationProfile CreateLadderProfile(InstallationProfile profile) =>
        profile.LaunchExperience == LaunchExperience.Ladder
            ? profile
            : new InstallationProfile
            {
                Type = profile.Type,
                LaunchExperience = LaunchExperience.Ladder,
                InstallDirectory = profile.InstallDirectory,
                IsInstallDirectoryValidated = profile.IsInstallDirectoryValidated
            };

    internal static D2RLoaderExtensionInfo CreateLadderExtensionInfo(
        InstallationProfile profile,
        string name,
        string fileName,
        D2RLoaderExtensionKind kind,
        bool isLadderDisabled)
    {
        var folder = kind == D2RLoaderExtensionKind.Plugin ? "plugins" : "patches";
        var relative = isLadderDisabled
            ? Path.Combine("ladder-disabled", folder, fileName)
            : Path.Combine(folder, fileName);
        var loaderFolder = kind == D2RLoaderExtensionKind.Plugin
                           && fileName.EndsWith(".rlplugin.dll", StringComparison.OrdinalIgnoreCase)
            ? "rl"
            : "d2rloader";
        var filePath = string.IsNullOrWhiteSpace(profile.InstallDirectory)
            ? relative
            : Path.Combine(
                profile.InstallDirectory,
                "mods",
                ModInstallationPaths.LadderModName,
                loaderFolder,
                relative);
        return new D2RLoaderExtensionInfo
        {
            Name = name,
            FileName = fileName,
            FilePath = filePath,
            Kind = kind,
            Scope = D2RLoaderExtensionScope.Reimagined,
            IsEnabled = !isLadderDisabled,
            IsLadderDisabled = isLadderDisabled
        };
    }

    internal static bool HasExistingConfig(
        InstallationProfile profile,
        D2RLoaderExtensionInfo entry,
        LadderBundleResponse? activeBundle = null)
    {
        try
        {
            return Resolve(profile, entry, activeBundle).File is not null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    internal static ExtensionConfigTarget Resolve(
        InstallationProfile profile,
        D2RLoaderExtensionInfo entry,
        LadderBundleResponse? activeBundle = null)
    {
        if (profile.LaunchExperience == LaunchExperience.Offline)
            throw new InvalidOperationException("Configuration editing is not available in Offline mode.");
        if (profile.LaunchExperience == LaunchExperience.Ladder)
        {
            if (entry.Scope == D2RLoaderExtensionScope.Global
                || IsLockedLadderExtension(entry.FileName, entry.Kind, activeBundle))
            {
                throw new InvalidOperationException("This configuration is locked in Ladder mode.");
            }
        }
        else if (entry.Kind == D2RLoaderExtensionKind.Plugin && IsNonEditableExtension(entry.FileName))
        {
            throw new InvalidOperationException("This configuration cannot be edited in the launcher.");
        }

        var modRoot = LocalPluginInstallService.ResolveRoot(profile);
        var modDirectory = Path.GetDirectoryName(modRoot)!;
        var game = Path.GetDirectoryName(Path.GetDirectoryName(modDirectory))!;
        var global = entry.Scope == D2RLoaderExtensionScope.Global;
        var modName = ModInstallationPaths.ModName(profile.LaunchExperience);
        if (Path.GetFileName(entry.FileName) != entry.FileName || entry.FileName.Contains('\\'))
            throw new InvalidDataException("Invalid extension filename.");
        var folder = entry.Kind switch
        {
            D2RLoaderExtensionKind.Plugin when entry.FileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) => "plugins",
            D2RLoaderExtensionKind.Patch when entry.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) => "patches",
            _ => throw new InvalidDataException("Unsupported extension file.")
        };
        var prefix = entry.IsLadderDisabled
            ? "ladder-disabled/"
            : entry.IsEnabled
                ? ""
                : "launcher-disabled/";
        var relative = prefix + folder + "/" + entry.FileName;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var entryFullPath = Path.GetFullPath(entry.FilePath);
        string? root = null;
        foreach (var loaderFolder in new[] { "d2rloader", "rl" })
        {
            var rawRoot = global
                ? Path.Combine(profile.InstallDirectory!, loaderFolder)
                : Path.Combine(profile.InstallDirectory!, "mods", modName, loaderFolder);
            var expected = Path.GetFullPath(Path.Combine(rawRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (entryFullPath.Equals(expected, comparison))
            {
                root = global ? Path.Combine(game, loaderFolder) : Path.Combine(modDirectory, loaderFolder);
                break;
            }
        }

        if (root is null)
            throw new InvalidDataException("The extension is outside the selected installation and scope.");
        var source = LocalPluginInstallService.SafePath(root, relative);
        if (!System.IO.File.Exists(source)) throw new FileNotFoundException("The extension changed. Refresh the list and retry.", source);
        if (entry.Kind == D2RLoaderExtensionKind.Patch) return new(Path.GetDirectoryName(source)!, source);
        var config = LocalPluginInstallService.SafePath(root, "config");
        if (!Directory.Exists(config)) throw new DirectoryNotFoundException("No config folder exists for this scope yet. Run the plugin once to generate its settings.");
        var stem = Normalize(Path.GetFileNameWithoutExtension(entry.FileName));
        var files = Directory.EnumerateFiles(config).Where(IsTextConfig).ToArray();
        var matches = files
            .Where(path => Normalize(Path.GetFileNameWithoutExtension(path)) == stem)
            .ToArray();
        if (matches.Length == 0 && ConfigStemAliases.TryGetValue(stem, out var aliasStem))
        {
            matches = files
                .Where(path => Normalize(Path.GetFileNameWithoutExtension(path)) == aliasStem)
                .ToArray();
        }

        return new(config, matches.Length == 1 ? ValidateSelection(profile, new(config, null), matches[0], activeBundle) : null);
    }

    internal static string ValidateSelection(
        InstallationProfile profile,
        ExtensionConfigTarget target,
        string path,
        LadderBundleResponse? activeBundle = null)
    {
        if (profile.LaunchExperience == LaunchExperience.Offline)
            throw new InvalidOperationException("Configuration editing is not available in Offline mode.");
        if (profile.LaunchExperience == LaunchExperience.Ladder)
        {
            if (string.IsNullOrWhiteSpace(profile.InstallDirectory))
                throw new InvalidOperationException("This configuration is locked in Ladder mode.");
            var expectedLadderD2RLoaderConfigRoot = Path.Combine(
                profile.InstallDirectory,
                "mods",
                ModInstallationPaths.LadderModName,
                "d2rloader",
                "config");
            var expectedLadderRlConfigRoot = Path.Combine(
                profile.InstallDirectory,
                "mods",
                ModInstallationPaths.LadderModName,
                "rl",
                "config");
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var fullTargetRoot = Path.GetFullPath(target.Root);
            var isAllowedLadderConfigRoot =
                fullTargetRoot.Equals(Path.GetFullPath(expectedLadderD2RLoaderConfigRoot), comparison)
                || fullTargetRoot.Equals(Path.GetFullPath(expectedLadderRlConfigRoot), comparison);
            if (!isAllowedLadderConfigRoot || IsLockedLadderConfigPath(path, activeBundle))
            {
                throw new InvalidOperationException("This configuration is locked in Ladder mode.");
            }
        }
        else if (IsNonEditableConfigPath(path))
        {
            throw new InvalidOperationException("This configuration cannot be edited in the launcher.");
        }

        if (!IsTextConfig(path)) throw new InvalidDataException("Choose a text configuration file.");
        var relative = Path.GetRelativePath(target.Root, Path.GetFullPath(path)).Replace('\\', '/');
        var safe = LocalPluginInstallService.SafePath(target.Root, relative);
        if (!System.IO.File.Exists(safe)) throw new FileNotFoundException("The configuration file no longer exists.", safe);
        return safe;
    }

    internal static bool IsTextConfigFile(string path) => IsTextConfig(path);

    internal static string GetCanonicalConfigStem(string path)
    {
        var stem = Normalize(Path.GetFileNameWithoutExtension(path));
        return ConfigStemAliases.TryGetValue(stem, out var alias) ? alias : stem;
    }

    private static bool IsTextConfig(string path) => new[] { ".toml", ".json", ".ini", ".cfg", ".yaml", ".yml", ".txt" }
        .Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private static string Normalize(string name)
    {
        if (name.EndsWith(".rlplugin", StringComparison.OrdinalIgnoreCase)) name = name[..^".rlplugin".Length];
        if (name.StartsWith("d2rl-", StringComparison.OrdinalIgnoreCase)) name = name[5..];
        return string.Concat(name.Where(char.IsLetterOrDigit)).ToUpperInvariant();
    }
}
