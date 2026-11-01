using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Threading;
using ReimaginedLauncher.Generators;

namespace ReimaginedLauncher.Utilities;

public sealed class BackupEntry
{
    public required string Name { get; init; }
    public required string BackupPath { get; init; }
    public required DateTime CreatedAt { get; init; }
    public int FileCount { get; init; }
    public bool IsArchive { get; init; }
    public long SizeBytes { get; init; }
    public string Summary => $"{CreatedAt:g} · {FileCount} files · {FormatSize(SizeBytes)} · {(IsArchive ? "zip" : "folder")}";

    private static string FormatSize(long sizeBytes)
    {
        string[] suffixes = ["B", "KB", "MB", "GB", "TB"];
        var size = (double)Math.Max(sizeBytes, 0);
        var suffixIndex = 0;

        while (size >= 1024 && suffixIndex < suffixes.Length - 1)
        {
            size /= 1024;
            suffixIndex++;
        }

        return suffixIndex == 0
            ? $"{size:0} {suffixes[suffixIndex]}"
            : $"{size:0.##} {suffixes[suffixIndex]}";
    }
}

public static class BackupService
{
    private const int DefaultBackupIntervalMinutes = 60;
    private const int DefaultBackupAmount = 10;
    private const string DefaultBackupDirectoryName = "ReimaginedLauncherBackups";
    private static readonly DispatcherTimer BackupTimer = new();
    private static bool _isCreatingBackup;

    static BackupService()
    {
        BackupTimer.Tick += async (_, _) => await CreateBackupAsync("scheduled");
    }

    public static bool ApplyDefaultSettings()
    {
        var settingsChanged = false;
        var profile = MainWindow.Settings.CurrentProfile;

        if (profile.BackupIntervalMinutes <= 0)
        {
            profile.BackupIntervalMinutes = DefaultBackupIntervalMinutes;
            settingsChanged = true;
        }

        if (profile.BackupAmount <= 0)
        {
            profile.BackupAmount = DefaultBackupAmount;
            settingsChanged = true;
        }

        if (string.IsNullOrWhiteSpace(profile.BackupSaveDirectory))
        {
            var defaultBackupDirectory = GetDefaultBackupDirectory();
            if (!string.IsNullOrWhiteSpace(defaultBackupDirectory))
            {
                profile.BackupSaveDirectory = defaultBackupDirectory;
                settingsChanged = true;
            }
        }

        return settingsChanged;
    }

    public static void UpdateSchedule()
    {
        BackupTimer.Stop();
        TrimBackups();

        if (!CanRunAutomaticBackups())
        {
            return;
        }

        BackupTimer.Interval = TimeSpan.FromMinutes(MainWindow.Settings.CurrentProfile.BackupIntervalMinutes);
        BackupTimer.Start();
    }

    public static IReadOnlyList<BackupEntry> GetBackups()
    {
        var backupRoot = MainWindow.Settings.CurrentProfile.BackupSaveDirectory;
        if (string.IsNullOrWhiteSpace(backupRoot) || !Directory.Exists(backupRoot))
        {
            return [];
        }

        var directoryBackups = Directory.GetDirectories(backupRoot, "*-backup", SearchOption.TopDirectoryOnly)
            .Select(directoryPath =>
            {
                var directoryInfo = new DirectoryInfo(directoryPath);
                return new BackupEntry
                {
                    Name = directoryInfo.Name,
                    BackupPath = directoryPath,
                    CreatedAt = directoryInfo.CreationTime,
                    FileCount = Directory.GetFiles(directoryPath, "*", SearchOption.AllDirectories).Length,
                    SizeBytes = GetDirectorySize(directoryPath),
                    IsArchive = false
                };
            });

        var archiveBackups = Directory.GetFiles(backupRoot, "*-backup.zip", SearchOption.TopDirectoryOnly)
            .Select(archivePath =>
            {
                var fileInfo = new FileInfo(archivePath);
                return new BackupEntry
                {
                    Name = Path.GetFileNameWithoutExtension(fileInfo.Name),
                    BackupPath = archivePath,
                    CreatedAt = fileInfo.CreationTime,
                    FileCount = GetArchiveFileCount(archivePath),
                    SizeBytes = fileInfo.Length,
                    IsArchive = true
                };
            });

        return directoryBackups
            .Concat(archiveBackups)
            .OrderByDescending(entry => entry.CreatedAt)
            .ToList();
    }

    public static string GetResolvedSaveDirectory()
    {
        return GetResolvedSaveDirectory(MainWindow.Settings.CurrentProfile);
    }

    internal static string GetResolvedSaveDirectory(InstallationProfile profile, string? savedGamesPath = null)
    {

        // D2RMM profiles must always use the user-selected save directory.
        if (profile.Type == InstallationType.D2RMM)
        {
            return !string.IsNullOrWhiteSpace(profile.SaveDirectory) ? profile.SaveDirectory : string.Empty;
        }

        // If the user has manually set a save directory, use it.
        if (profile.LaunchExperience != LaunchExperience.Ladder && !string.IsNullOrWhiteSpace(profile.SaveDirectory))
        {
            return profile.SaveDirectory;
        }

        return GetAutoResolvedSaveDirectory(profile, savedGamesPath);
    }

    public static string GetAutoResolvedSaveDirectory()
    {
        return GetAutoResolvedSaveDirectory(MainWindow.Settings.CurrentProfile);
    }

    private static string GetAutoResolvedSaveDirectory(InstallationProfile profile, string? savedGamesPath = null)
    {
        var savePath = GetSavePathFromModInfo(profile);
        if (string.IsNullOrWhiteSpace(savePath))
        {
            return string.Empty;
        }

        var trimmedSavePath = savePath.Trim().Trim('/', '\\');
        savedGamesPath ??= SaveFileService.GetSavedGamesPath();
        if (string.IsNullOrWhiteSpace(savedGamesPath))
        {
            return string.Empty;
        }

        var d2rPath = SaveFileService.ResolveDirectoryCaseInsensitive(savedGamesPath, "Diablo II Resurrected");
        if (d2rPath == null)
        {
            return string.Empty;
        }

        var modsPath = SaveFileService.ResolveDirectoryCaseInsensitive(d2rPath, "mods");
        if (modsPath == null)
        {
            return string.Empty;
        }

        return Path.Combine(modsPath, trimmedSavePath);
    }

    public static Task<bool> CreateLaunchBackupAsync()
    {
        return CreateBackupAsync("launch");
    }

    public static async Task<bool> CreateBackupAsync(string? backupReason = null)
    {
        if (_isCreatingBackup)
        {
            return false;
        }

        var sourceDirectory = GetResolvedSaveDirectory();
        if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
        {
            Notifications.SendNotification("Save directory not found. Check your install and modinfo.json.", "Warning");
            return false;
        }

        if (!Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories).Any())
        {
            Notifications.SendNotification("No save files found to back up.", "Warning");
            return false;
        }

        var backupRoot = MainWindow.Settings.CurrentProfile.BackupSaveDirectory;
        if (string.IsNullOrWhiteSpace(backupRoot))
        {
            Notifications.SendNotification("Backup directory not set.", "Warning");
            return false;
        }

        if (MainWindow.Settings.CurrentProfile.BackupAmount <= 0)
        {
            Notifications.SendNotification("Backup amount must be greater than 0.", "Warning");
            return false;
        }

        Directory.CreateDirectory(backupRoot);

        _isCreatingBackup = true;
        try
        {
            var backupName = BuildBackupName(backupReason);
            var backupFilePath = Path.Combine(backupRoot, $"{backupName}.zip");
            
            var excludedDirectories = new List<string>();
            var excludedFiles = new List<string>();
            
            var normalizedSource = NormalizeDirectoryPath(sourceDirectory);
            var normalizedBackupRoot = NormalizeDirectoryPath(backupRoot);

            // If the backup root is a subdirectory of the source, we must exclude the entire root to avoid recursion.
            if (normalizedBackupRoot.StartsWith(normalizedSource + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                excludedDirectories.Add(backupRoot);
            }
            else if (string.Equals(normalizedSource, normalizedBackupRoot, StringComparison.OrdinalIgnoreCase))
            {
                // Exclude existing backups when they are in the same folder.
                foreach (var backup in GetBackups())
                {
                    if (backup.IsArchive)
                    {
                        excludedFiles.Add(backup.BackupPath);
                    }
                    else
                    {
                        excludedDirectories.Add(backup.BackupPath);
                    }
                }
            }

            await CreateZipBackupAsync(
                sourceDirectory,
                backupFilePath,
                excludedDirectories: excludedDirectories,
                excludedFiles: excludedFiles);
            TrimBackups();

            Notifications.SendNotification($"Backup created: {backupName}", "Success");
            return true;
        }
        catch (Exception ex)
        {
            Notifications.SendNotification($"Backup failed: {ex.Message}", "Warning");
            return false;
        }
        finally
        {
            _isCreatingBackup = false;
        }
    }

    public static async Task<bool> RestoreBackupAsync(BackupEntry? backupEntry)
    {
        if (backupEntry == null || !BackupExists(backupEntry))
        {
            Notifications.SendNotification("Select a backup to restore.", "Warning");
            return false;
        }

        var destinationDirectory = GetResolvedSaveDirectory();
        if (string.IsNullOrWhiteSpace(destinationDirectory))
        {
            Notifications.SendNotification("Save directory could not be resolved from modinfo.json.", "Warning");
            return false;
        }

        try
        {
            Directory.CreateDirectory(destinationDirectory);
            List<string> errors;
            if (backupEntry.IsArchive)
            {
                errors = await ExtractArchiveAsync(backupEntry.BackupPath, destinationDirectory);
            }
            else
            {
                errors = await CopyDirectoryAsync(backupEntry.BackupPath, destinationDirectory, overwrite: true);
            }

            if (errors.Count > 0)
            {
                var errorSummary = string.Join(Environment.NewLine, errors.Take(3));
                if (errors.Count > 3)
                {
                    errorSummary += $"{Environment.NewLine}...and {errors.Count - 3} more files failed.";
                }

                Notifications.SendNotification($"Restored backup with errors:{Environment.NewLine}{errorSummary}", "Warning");
                return true;
            }

            Notifications.SendNotification($"Restored backup: {backupEntry.Name}", "Success");
            return true;
        }
        catch (Exception ex)
        {
            Notifications.SendNotification($"Restore failed: {ex.Message}", "Warning");
            return false;
        }
    }

    public static async Task<bool> RestoreBackupFromArchiveAsync(string? archivePath)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
        {
            Notifications.SendNotification("Select a valid .zip file to restore.", "Warning");
            return false;
        }

        if (!string.Equals(Path.GetExtension(archivePath), ".zip", StringComparison.OrdinalIgnoreCase))
        {
            Notifications.SendNotification("Backup archive must be a .zip file.", "Warning");
            return false;
        }

        var destinationDirectory = GetResolvedSaveDirectory();
        if (string.IsNullOrWhiteSpace(destinationDirectory))
        {
            Notifications.SendNotification("Save directory could not be resolved from modinfo.json.", "Warning");
            return false;
        }

        if (!ArchiveContainsSaveFiles(archivePath))
        {
            Notifications.SendNotification("Selected zip does not contain any .d2i or .d2s save files.", "Warning");
            return false;
        }

        try
        {
            Directory.CreateDirectory(destinationDirectory);
            var errors = await ExtractArchiveAsync(archivePath, destinationDirectory);

            if (errors.Count > 0)
            {
                var errorSummary = string.Join(Environment.NewLine, errors.Take(3));
                if (errors.Count > 3)
                {
                    errorSummary += $"{Environment.NewLine}...and {errors.Count - 3} more files failed.";
                }

                Notifications.SendNotification($"Restored backup with errors:{Environment.NewLine}{errorSummary}", "Warning");
                return true;
            }

            Notifications.SendNotification($"Restored backup from: {Path.GetFileName(archivePath)}", "Success");
            return true;
        }
        catch (Exception ex)
        {
            Notifications.SendNotification($"Restore failed: {ex.Message}", "Warning");
            return false;
        }
    }

    public static void EnforceBackupLimit()
    {
        TrimBackups();
    }

    private static bool CanRunAutomaticBackups()
    {
        var profile = MainWindow.Settings.CurrentProfile;
        return profile.AutomaticBackupsEnabled
               && profile.BackupIntervalMinutes > 0
               && profile.BackupAmount > 0
               && !string.IsNullOrWhiteSpace(profile.BackupSaveDirectory)
               && !string.IsNullOrWhiteSpace(GetResolvedSaveDirectory());
    }

    private static string BuildBackupName(string? backupReason)
    {
        var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");

        return backupReason switch
        {
            "launch" => $"{timestamp}-launch-backup",
            "scheduled" => $"{timestamp}-scheduled-backup",
            _ => $"{timestamp}-backup"
        };
    }

    private static string GetDefaultBackupDirectory()
    {
        var savedGamesPath = SaveFileService.GetSavedGamesPath();
        if (string.IsNullOrWhiteSpace(savedGamesPath))
        {
            return string.Empty;
        }

        var d2rPath = SaveFileService.ResolveDirectoryCaseInsensitive(savedGamesPath, "Diablo II Resurrected");
        if (d2rPath == null)
        {
            return string.Empty;
        }

        return Path.Combine(d2rPath, DefaultBackupDirectoryName);
    }

    private static void TrimBackups()
    {
        var maxBackups = MainWindow.Settings.CurrentProfile.BackupAmount;
        if (maxBackups <= 0)
        {
            return;
        }

        foreach (var backup in GetBackups().Skip(maxBackups))
        {
            DeleteBackup(backup);
        }
    }

    private static bool BackupExists(BackupEntry backupEntry)
    {
        return backupEntry.IsArchive
            ? File.Exists(backupEntry.BackupPath)
            : Directory.Exists(backupEntry.BackupPath);
    }

    private static void DeleteBackup(BackupEntry backupEntry)
    {
        if (backupEntry.IsArchive)
        {
            if (File.Exists(backupEntry.BackupPath))
            {
                File.Delete(backupEntry.BackupPath);
            }

            return;
        }

        if (Directory.Exists(backupEntry.BackupPath))
        {
            Directory.Delete(backupEntry.BackupPath, recursive: true);
        }
    }

    private static async Task<List<string>> CopyDirectoryAsync(
        string sourceDirectory,
        string destinationDirectory,
        bool overwrite,
        IEnumerable<string>? excludedDirectories = null,
        IEnumerable<string>? excludedFiles = null)
    {
        var errors = new List<string>();
        Directory.CreateDirectory(destinationDirectory);
        var excludedDirectoryPaths = excludedDirectories?
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(NormalizeDirectoryPath)
            .ToArray() ?? [];

        var excludedFilePaths = excludedFiles?
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];

        foreach (var filePath in Directory.GetFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var fullPath = Path.GetFullPath(filePath);
            if (excludedFilePaths.Contains(fullPath))
            {
                continue;
            }

            if (excludedDirectoryPaths.Any(excludedDirectory => IsPathWithinDirectory(fullPath, excludedDirectory)))
            {
                continue;
            }

            var relativePath = Path.GetRelativePath(sourceDirectory, filePath);
            var destinationFilePath = Path.Combine(destinationDirectory, relativePath);
            var destinationFolder = Path.GetDirectoryName(destinationFilePath);

            if (!string.IsNullOrWhiteSpace(destinationFolder))
            {
                Directory.CreateDirectory(destinationFolder);
            }

            try
            {
                await using var sourceStream = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                await using var destinationStream = File.Open(destinationFilePath, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await sourceStream.CopyToAsync(destinationStream);
            }
            catch (Exception ex)
            {
                var fileName = Path.GetFileName(destinationFilePath);
                var message = ex.Message.Replace(destinationFilePath, fileName, StringComparison.OrdinalIgnoreCase);
                errors.Add($"{destinationFilePath}:{Environment.NewLine}{message}");
            }
        }

        return errors;
    }

    private static Task CreateZipBackupAsync(
        string sourceDirectory,
        string destinationArchivePath,
        IEnumerable<string>? excludedDirectories = null,
        IEnumerable<string>? excludedFiles = null)
    {
        return Task.Run(async () =>
        {
            var excludedDirectoryPaths = excludedDirectories?
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(NormalizeDirectoryPath)
                .ToArray() ?? [];

            var excludedFilePaths = excludedFiles?
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(Path.GetFullPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];

            var fullDestinationPath = Path.GetFullPath(destinationArchivePath);

            await using var destinationStream = File.Open(destinationArchivePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            using var archive = new ZipArchive(destinationStream, ZipArchiveMode.Create);

            foreach (var filePath in Directory.GetFiles(sourceDirectory, "*", SearchOption.AllDirectories))
            {
                var fullPath = Path.GetFullPath(filePath);

                if (string.Equals(fullPath, fullDestinationPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (excludedFilePaths.Contains(fullPath))
                {
                    continue;
                }

                // Exclude files that match the backup naming pattern to avoid recursive backups or including other backups.
                if (filePath.EndsWith("-backup.zip", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (excludedDirectoryPaths.Any(excludedDirectory => IsPathWithinDirectory(fullPath, excludedDirectory)))
                {
                    continue;
                }

                var relativePath = Path.GetRelativePath(sourceDirectory, filePath)
                    .Replace(Path.DirectorySeparatorChar, '/');
                var entry = archive.CreateEntry(relativePath, CompressionLevel.Optimal);

                await using var sourceStream = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                await using var entryStream = entry.Open();
                await sourceStream.CopyToAsync(entryStream);
            }
        });
    }

    private static Task<List<string>> ExtractArchiveAsync(string archivePath, string destinationDirectory)
    {
        return Task.Run(() =>
        {
            var errors = new List<string>();
            ZipPermissionSanitizer.StripUnixPermissions(archivePath);
            using var archive = ZipFile.OpenRead(archivePath);
            foreach (var entry in archive.Entries.Where(entry => !string.IsNullOrEmpty(entry.Name)))
            {
                var destinationPath = Path.Combine(destinationDirectory, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                var destinationFolder = Path.GetDirectoryName(destinationPath);

                if (!string.IsNullOrWhiteSpace(destinationFolder))
                {
                    Directory.CreateDirectory(destinationFolder);
                }

                try
                {
                    entry.ExtractToFile(destinationPath, overwrite: true);
                }
                catch (Exception ex)
                {
                    var fileName = Path.GetFileName(destinationPath);
                    var message = ex.Message.Replace(destinationPath, fileName, StringComparison.OrdinalIgnoreCase);
                    errors.Add($"{destinationPath}:{Environment.NewLine}{message}");
                }
            }

            return errors;
        });
    }

    private static bool ArchiveContainsSaveFiles(string archivePath)
    {
        try
        {
            using var archive = ZipFileService.OpenRead(archivePath);
            return archive.Entries.Any(entry =>
            {
                if (string.IsNullOrEmpty(entry.Name))
                {
                    return false;
                }

                var extension = Path.GetExtension(entry.Name);
                return string.Equals(extension, ".d2i", StringComparison.OrdinalIgnoreCase)
                       || string.Equals(extension, ".d2s", StringComparison.OrdinalIgnoreCase);
            });
        }
        catch
        {
            return false;
        }
    }

    private static int GetArchiveFileCount(string archivePath)
    {
        try
        {
            using var archive = ZipFileService.OpenRead(archivePath);
            return archive.Entries.Count(entry => !string.IsNullOrEmpty(entry.Name));
        }
        catch
        {
            return 0;
        }
    }

    private static long GetDirectorySize(string directoryPath)
    {
        try
        {
            return Directory.GetFiles(directoryPath, "*", SearchOption.AllDirectories)
                .Select(filePath => new FileInfo(filePath).Length)
                .Sum();
        }
        catch
        {
            return 0;
        }
    }

    private static string NormalizeDirectoryPath(string path)
    {
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static bool IsPathWithinDirectory(string path, string directoryPath)
    {
        var normalizedPath = Path.GetFullPath(path);
        return normalizedPath.StartsWith(
            directoryPath + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetSavePathFromModInfo(InstallationProfile profile)
    {
        var modInfoPath = GetModInfoPath(profile);
        if (string.IsNullOrWhiteSpace(modInfoPath) || !File.Exists(modInfoPath))
        {
            return null;
        }

        try
        {
            var modInfo = JsonSerializer.Deserialize<ModInfo>(
                File.ReadAllText(modInfoPath),
                SerializerOptions.PropertyNameCaseInsensitive);
            return modInfo?.SavePath;
        }
        catch
        {
            return null;
        }
    }

    private static string? GetModInfoPath(InstallationProfile profile)
    {
        var installDirectory = profile.InstallDirectory;
        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            return null;
        }

        if (profile.Type == InstallationType.D2RMM)
        {
            var resolvedFolder = InstallDirectoryValidator.ResolveD2RmmModFolder(installDirectory);
            if (resolvedFolder == null)
                return null;
            var d2rmmPath = Path.Combine(resolvedFolder, "modinfo.json");
            return File.Exists(d2rmmPath) ? d2rmmPath : null;
        }

        if (profile.LaunchExperience == LaunchExperience.Ladder)
        {
            return ModInstallationPaths.FindLadderModInfo(installDirectory);
        }

        // For normal B.net and Steam launches, use the canonical Reimagined.mpq location.
        var modsPath = SaveFileService.ResolveDirectoryCaseInsensitive(installDirectory, "mods");
        if (modsPath == null)
        {
            return null;
        }

        var reimaginedPath = SaveFileService.ResolveDirectoryCaseInsensitive(modsPath, "Reimagined");
        if (reimaginedPath == null)
        {
            return null;
        }

        var mpqPath = SaveFileService.ResolveDirectoryCaseInsensitive(reimaginedPath, "Reimagined.mpq");
        if (mpqPath == null)
        {
            return null;
        }

        var modInfoPath = Path.Combine(mpqPath, "modinfo.json");
        return File.Exists(modInfoPath) ? modInfoPath : null;
    }

    private sealed class ModInfo
    {
        public string? SavePath { get; init; }
    }
}
