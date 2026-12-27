using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ReimaginedLauncher.Utilities;

internal static class LadderRuntimeFileService
{
    private const string ManagementDirectoryName = ".reimagined-launcher";
    private const string RuntimeDirectoryName = "isolated-ladder-runtime";
    private static readonly string[] LoaderFolders = ["d2rloader", "rl"];

    private static readonly string[] MutableSignedPathSuffixes =
    [
        "/Reimagined.mpq/modinfo.json",
        "/Reimagined/modinfo.json",
        "/Reimagined.mpq/data/global/ui/layouts/characterselectpanelhd.json",
        "/Reimagined.mpq/data/global/ui/layouts/controller/characterselectpanelhd.json"
    ];

    internal static string RestoreOrCaptureBaseline(string installDirectory, string targetPath)
    {
        var baselinePath = GetBaselinePath(installDirectory, targetPath);
        Directory.CreateDirectory(Path.GetDirectoryName(baselinePath)!);

        if (File.Exists(baselinePath))
        {
            File.Copy(baselinePath, targetPath, overwrite: true);
        }
        else
        {
            File.Copy(targetPath, baselinePath, overwrite: false);
        }

        return baselinePath;
    }

    /// <summary>
    /// The pristine copy of <paramref name="targetPath"/> if one has already been
    /// captured, or null. Unlike <see cref="RestoreOrCaptureBaseline"/> this never
    /// captures one, which is what makes it safe to call at times when the target
    /// may already be rewritten - capturing then would enshrine a ladder's
    /// savepath as the mod's pristine one, and every later restore would put the
    /// player back on the ladder folder instead of their own.
    /// </summary>
    internal static string? TryGetExistingBaselinePath(string installDirectory, string targetPath)
    {
        try
        {
            var baselinePath = GetBaselinePath(installDirectory, targetPath);
            return File.Exists(baselinePath) ? baselinePath : null;
        }
        catch (Exception exception) when (exception is InvalidDataException or ArgumentException or IOException)
        {
            return null;
        }
    }

    internal static string GetBaselinePath(string installDirectory, string targetPath)
    {
        var root = Path.GetFullPath(installDirectory).TrimEnd(Path.DirectorySeparatorChar)
                   + Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(targetPath);
        if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("A ladder runtime file is outside the D2R installation.");
        }

        var relativePath = Path.GetRelativePath(root, target);
        return Path.Combine(root, ManagementDirectoryName, RuntimeDirectoryName, relativePath);
    }

    internal static bool IsPlayerFilterPath(string targetPath)
    {
        var normalized = ModInstallationPaths.ToSignedPath(targetPath.Replace('\\', '/'));
        foreach (var loaderFolder in LoaderFolders)
        {
            if (normalized.Equals($"mods/Reimagined/{loaderFolder}/config/filter.json", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var filterFolderPrefix = $"mods/Reimagined/{loaderFolder}/config/filter/";
            if (normalized.StartsWith(filterFolderPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var fileName = normalized[filterFolderPrefix.Length..];
                return fileName.Length > 5
                       && !fileName.Contains('/')
                       && fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    internal static bool IsMutableSignedPath(string targetPath)
    {
        var normalized = ModInstallationPaths.ToSignedPath(targetPath);
        return MutableSignedPathSuffixes.Any(suffix =>
            normalized.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Files D2RLoader and its plugins write while the game runs: logs, and
    /// every config. A config decides nothing on its own - code comes only from
    /// signed plugins - and plugins create and rewrite theirs on launch (Item
    /// Roll Ranges, Controller QOL's per-character files). The configs that do
    /// decide ladder rules ship in the bundle; callers check bundle files first,
    /// so those stay hash-enforced and are replaced on repair.
    /// </summary>
    internal static bool IsGeneratedRuntimePath(string targetPath)
    {
        var normalized = ModInstallationPaths.ToSignedPath(targetPath);
        return normalized.StartsWith("mods/Reimagined/d2rloader/logs/", StringComparison.OrdinalIgnoreCase)
               || normalized.StartsWith("mods/Reimagined/d2rloader/config/", StringComparison.OrdinalIgnoreCase)
               || normalized.StartsWith("mods/Reimagined/rl/logs/", StringComparison.OrdinalIgnoreCase)
               || normalized.StartsWith("mods/Reimagined/rl/config/", StringComparison.OrdinalIgnoreCase);
    }

    internal static void DeleteBaselines(string installDirectory)
    {
        var root = Path.Combine(installDirectory, ManagementDirectoryName, RuntimeDirectoryName);
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
