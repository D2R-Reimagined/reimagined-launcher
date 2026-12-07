using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ReimaginedLauncher.HttpClients.Models;

namespace ReimaginedLauncher.Utilities;

public sealed record D2RLoaderInstallProgress(string Message, double? Percentage = null);
public sealed record D2RLoaderUpdateCheckResult(
    string InstalledVersion,
    string LatestVersion,
    bool IsUpdateAvailable);

public sealed class D2RLoaderInstallerService
{
    private const string DownloadUrl = "https://d2rloader.net/downloads/latest";
    private const string VersionUrl = "https://d2rloader.net/api/v1/version";
    private const string LoaderExecutableName = "D2RLoader.exe";
    private const string ReimaginedHostExecutableName = "ReimaginedHost.exe";
    private const string ReimaginedSidecarFileName = "ReimaginedHost.rlpk";
    private const long MaxPinnedArchiveBytes = 128L * 1024 * 1024;
    private static readonly string[] PinnedFileNames = [LoaderExecutableName, "D2RCore.dll", "d2rloader.mpq"];
    private static readonly string[] ReimaginedPinnedFileNames =
        [ReimaginedHostExecutableName, ReimaginedSidecarFileName, "D2RRCore.dll", "ReimaginedHostRunner.dll", "ReimaginedRuntime.dll"];
    private static readonly string[] ReimaginedLegacyPinnedFileNames =
        [ReimaginedHostExecutableName, "D2RRCore.dll", "ReimaginedHostRunner.dll", "ReimaginedRuntime.dll"];
    private readonly HttpClient _httpClient;

    public static string DisplayName(LadderLoaderType kind) =>
        kind == LadderLoaderType.ReimaginedLoader ? "Reimagined Loader" : "D2RLoader";

    public static string ExecutableName(LadderLoaderType kind) =>
        kind == LadderLoaderType.ReimaginedLoader ? ReimaginedHostExecutableName : LoaderExecutableName;

    internal static bool ShouldPromptForInstall(
        string? installDirectory,
        LaunchExperience experience,
        LadderLoaderType? ladderLoaderType = null,
        bool hasPinnedLadderLoader = false)
    {
        if (experience is not (LaunchExperience.Online or LaunchExperience.Ladder))
        {
            return false;
        }

        if (experience == LaunchExperience.Ladder
            && (ladderLoaderType != LadderLoaderType.D2RLoader || hasPinnedLadderLoader))
        {
            return false;
        }

        if (experience == LaunchExperience.Online
            && InstallDirectoryValidator.IsValidInstallDirectory(installDirectory)
            && LocalD2rdsRigService.ReimaginedLoaderProblem(installDirectory!) is null)
        {
            return false;
        }

        return InstallDirectoryValidator.IsValidInstallDirectory(installDirectory)
               && !D2RLoaderService.IsInstalled(installDirectory);
    }

    public D2RLoaderInstallerService(HttpClient httpClient)
    {
        _httpClient = httpClient;
        _httpClient.Timeout = TimeSpan.FromMinutes(10);
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("D2R-Reimagined-Launcher");
    }

    /// <summary>
    /// Downloads and installs D2RLoader. Pass <paramref name="minimumVersion"/>
    /// to also upgrade an install that is already present but older than a
    /// ladder requires - without it an existing install is always left alone.
    /// Pass <paramref name="forceDownload"/> after a published-version check
    /// to replace an older installed loader with the latest download.
    /// Only the latest published build can be fetched, so an install that is
    /// still too old afterwards is reported rather than retried.
    /// </summary>
    public async Task InstallAsync(
        string? installDirectory,
        IProgress<D2RLoaderInstallProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? minimumVersion = null,
        bool forceDownload = false)
    {
        var normalized = InstallDirectoryValidator.NormalizeInstallDirectory(installDirectory);
        if (!InstallDirectoryValidator.IsValidInstallDirectory(normalized))
        {
            throw new InvalidOperationException(
                "Select the Diablo II: Resurrected folder that contains D2R.exe before installing D2RLoader.");
        }

        if (!forceDownload
            && D2RLoaderService.IsInstalled(normalized)
            && SatisfiesMinimum(normalized!, minimumVersion))
        {
            return;
        }

        var tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "d2r-reimagined-launcher",
            "d2rloader-installs",
            Guid.NewGuid().ToString("N"));
        var archivePath = Path.Combine(tempDirectory, "D2RLoader.zip");
        var stagingDirectory = Path.Combine(tempDirectory, "staging");

        Directory.CreateDirectory(tempDirectory);

        try
        {
            progress?.Report(new D2RLoaderInstallProgress("Connecting to d2rloader.net..."));
            using var response = await _httpClient.GetAsync(
                DownloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            response.EnsureSuccessStatusCode();

            var contentLength = response.Content.Headers.ContentLength;
            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var destination = new FileStream(
                             archivePath,
                             FileMode.Create,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 81920,
                             useAsync: true))
            {
                var buffer = new byte[81920];
                long downloaded = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    downloaded += read;
                    double? percentage = contentLength is > 0
                        ? downloaded * 100d / contentLength.Value
                        : null;
                    progress?.Report(new D2RLoaderInstallProgress("Downloading D2RLoader...", percentage));
                }
            }

            progress?.Report(new D2RLoaderInstallProgress("Extracting D2RLoader..."));
            await Task.Run(
                () => ExtractArchive(archivePath, stagingDirectory, cancellationToken),
                cancellationToken);

            progress?.Report(new D2RLoaderInstallProgress("Installing D2RLoader..."));
            await Task.Run(
                () => InstallExtractedFiles(stagingDirectory, normalized!, cancellationToken),
                cancellationToken);

            if (!D2RLoaderService.IsInstalled(normalized))
            {
                throw new InvalidDataException("The downloaded archive did not install D2RLoader.exe.");
            }
            if (!SatisfiesMinimum(normalized!, minimumVersion))
            {
                throw new InvalidDataException(
                    $"The latest published D2RLoader is older than the {minimumVersion} this ladder requires.");
            }

            progress?.Report(new D2RLoaderInstallProgress("D2RLoader installed.", 100));
        }
        finally
        {
            TryDeleteDirectory(tempDirectory);
        }
    }

    /// <summary>
    /// Installs the exact build a ladder pins, replacing a newer or older loader.
    /// <paramref name="download"/> writes the archive to the given path and must
    /// already have checked its size and SHA-256.
    /// </summary>
    public async Task InstallPinnedAsync(
        string? installDirectory,
        LadderD2RLoaderResponse loader,
        Func<string, CancellationToken, Task> download,
        IProgress<D2RLoaderInstallProgress>? progress = null,
        CancellationToken cancellationToken = default,
        LadderLoaderType? expectedKind = null)
    {
        var kind = expectedKind ?? loader.Kind;
        var label = DisplayName(kind);
        var executableName = ExecutableName(kind);
        var normalized = InstallDirectoryValidator.NormalizeInstallDirectory(installDirectory);
        if (!InstallDirectoryValidator.IsValidInstallDirectory(normalized))
        {
            throw new InvalidOperationException(
                $"Select the Diablo II: Resurrected folder that contains D2R.exe before installing {label}.");
        }
        if (!IsValidPin(loader, kind))
        {
            throw new InvalidDataException($"This ladder's {label} build is not valid.");
        }

        var tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "d2r-reimagined-launcher",
            "d2rloader-installs",
            Guid.NewGuid().ToString("N"));
        var archivePath = Path.Combine(tempDirectory, "loader.zip");
        var stagingDirectory = Path.Combine(tempDirectory, "staging");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            progress?.Report(new D2RLoaderInstallProgress($"Downloading {label} {loader.Version}..."));
            await download(archivePath, cancellationToken);

            progress?.Report(new D2RLoaderInstallProgress($"Extracting {label}..."));
            await Task.Run(
                () => ExtractArchive(archivePath, stagingDirectory, cancellationToken),
                cancellationToken);
            if ((await GetPinnedMismatchesAsync(stagingDirectory, loader, cancellationToken)).Count > 0)
            {
                throw new InvalidDataException(
                    $"The {label} {loader.Version} archive does not contain the files this ladder requires.");
            }

            progress?.Report(new D2RLoaderInstallProgress($"Installing {label} {loader.Version}..."));
            await Task.Run(
                () => InstallExtractedFiles(stagingDirectory, normalized!, cancellationToken, executableName),
                cancellationToken);

            var mismatches = await GetPinnedMismatchesAsync(normalized!, loader, cancellationToken);
            if (mismatches.Count > 0)
            {
                throw new InvalidDataException(
                    $"{label} {loader.Version} did not install cleanly ({string.Join(", ", mismatches)} still differ). Close D2R and try again.");
            }

            progress?.Report(new D2RLoaderInstallProgress($"{label} {loader.Version} installed.", 100));
        }
        finally
        {
            TryDeleteDirectory(tempDirectory);
        }
    }

    /// <summary>The pinned root files that are missing or differ under <paramref name="directory"/>.</summary>
    public static async Task<IReadOnlyList<string>> GetPinnedMismatchesAsync(
        string directory,
        LadderD2RLoaderResponse loader,
        CancellationToken cancellationToken = default)
    {
        var mismatches = new List<string>();
        foreach (var file in loader.Files)
        {
            var path = Path.Combine(directory, file.Path);
            if (!File.Exists(path) || new FileInfo(path).Length != file.SizeBytes)
            {
                mismatches.Add(file.Path);
                continue;
            }

            await using var stream = File.OpenRead(path);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
            if (!string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                mismatches.Add(file.Path);
            }
        }

        return mismatches;
    }

    /// <summary>A pin names exactly the loader's root files, so nothing from the API can point outside the game folder.</summary>
    internal static bool IsValidPin(LadderD2RLoaderResponse? loader, LadderLoaderType? expectedKind = null)
    {
        if (loader is not { SizeBytes: > 0 and <= MaxPinnedArchiveBytes } || !IsSha256(loader.Sha256))
            return false;
        var kind = expectedKind ?? loader.Kind;
        if (expectedKind is not null && loader.Kind != expectedKind.Value)
            return false;
        if (kind == LadderLoaderType.ReimaginedLoader)
        {
            var hasSidecar = loader.Files.Any(file =>
                string.Equals(file.Path, ReimaginedSidecarFileName, StringComparison.OrdinalIgnoreCase));
            var reimaginedFiles = hasSidecar ? ReimaginedPinnedFileNames : ReimaginedLegacyPinnedFileNames;
            var packedFileName = hasSidecar ? ReimaginedSidecarFileName : ReimaginedHostExecutableName;
            if (loader.Files.Count != reimaginedFiles.Length)
                return false;
            return reimaginedFiles.All(name => loader.Files.Count(file =>
                string.Equals(file.Path, name, StringComparison.OrdinalIgnoreCase)
                && file.SizeBytes >= (string.Equals(name, packedFileName, StringComparison.OrdinalIgnoreCase)
                    ? LocalD2rdsRigService.PackedHostMinimumBytes
                    : 1)
                && IsSha256(file.Sha256)) == 1);
        }

        if (loader.Files.Count != PinnedFileNames.Length)
            return false;
        return PinnedFileNames.All(name => loader.Files.Count(file =>
            string.Equals(file.Path, name, StringComparison.OrdinalIgnoreCase)
            && file.SizeBytes >= 1
            && IsSha256(file.Sha256)) == 1);
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    public async Task<D2RLoaderUpdateCheckResult> CheckForUpdateAsync(
        string? installDirectory,
        CancellationToken cancellationToken = default)
    {
        var inventory = D2RLoaderService.Discover(installDirectory);
        if (!inventory.IsInstalled)
        {
            throw new InvalidOperationException("D2RLoader is not installed.");
        }

        if (string.IsNullOrWhiteSpace(inventory.Version))
        {
            throw new InvalidDataException("The installed D2RLoader version could not be read.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await _httpClient.GetAsync(VersionUrl, timeout.Token);
        response.EnsureSuccessStatusCode();
        await using var content = await response.Content.ReadAsStreamAsync(timeout.Token);
        var published = await JsonSerializer.DeserializeAsync<D2RLoaderVersionResponse>(
            content,
            cancellationToken: timeout.Token);
        if (string.IsNullOrWhiteSpace(published?.Version))
        {
            throw new InvalidDataException("The D2RLoader version service returned an invalid response.");
        }

        if (!TryCompareSemanticVersions(published.Version, inventory.Version, out var comparison))
        {
            throw new InvalidDataException(
                $"D2RLoader version information could not be compared (installed: {inventory.Version}, published: {published.Version}).");
        }

        return new D2RLoaderUpdateCheckResult(
            inventory.Version,
            published.Version,
            comparison > 0);
    }

    internal static bool IsUpdateAvailable(string? installedVersion, string? latestVersion) =>
        TryCompareSemanticVersions(latestVersion, installedVersion, out var comparison) && comparison > 0;

    private static bool TryCompareSemanticVersions(string? left, string? right, out int comparison)
    {
        comparison = 0;
        if (!TryParseSemanticVersion(left, out var leftCore, out var leftPrerelease)
            || !TryParseSemanticVersion(right, out var rightCore, out var rightPrerelease))
        {
            return false;
        }

        comparison = leftCore.CompareTo(rightCore);
        if (comparison != 0)
        {
            return true;
        }

        comparison = ComparePrerelease(leftPrerelease, rightPrerelease);
        return true;
    }

    private static bool TryParseSemanticVersion(
        string? value,
        out Version core,
        out string[]? prerelease)
    {
        core = new Version(0, 0, 0, 0);
        prerelease = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var withoutBuild = value.Trim().TrimStart('v', 'V').Split('+', 2)[0];
        var parts = withoutBuild.Split('-', 2);
        if (!Version.TryParse(parts[0], out var parsed)
            || parsed.Major < 0
            || parsed.Minor < 0)
        {
            return false;
        }

        core = new Version(
            parsed.Major,
            parsed.Minor,
            Math.Max(0, parsed.Build),
            Math.Max(0, parsed.Revision));
        if (parts.Length == 2)
        {
            if (string.IsNullOrWhiteSpace(parts[1]))
            {
                return false;
            }

            prerelease = parts[1].Split('.');
        }

        return true;
    }

    private static int ComparePrerelease(string[]? left, string[]? right)
    {
        if (left is null)
        {
            return right is null ? 0 : 1;
        }
        if (right is null)
        {
            return -1;
        }

        for (var index = 0; index < Math.Min(left.Length, right.Length); index++)
        {
            var leftIsNumeric = long.TryParse(left[index], out var leftNumber);
            var rightIsNumeric = long.TryParse(right[index], out var rightNumber);
            int comparison;
            if (leftIsNumeric && rightIsNumeric)
            {
                comparison = leftNumber.CompareTo(rightNumber);
            }
            else if (leftIsNumeric != rightIsNumeric)
            {
                comparison = leftIsNumeric ? -1 : 1;
            }
            else
            {
                comparison = string.Compare(left[index], right[index], StringComparison.Ordinal);
            }

            if (comparison != 0)
            {
                return comparison;
            }
        }

        return left.Length.CompareTo(right.Length);
    }

    private static bool SatisfiesMinimum(string installDirectory, string? minimumVersion)
    {
        if (string.IsNullOrWhiteSpace(minimumVersion)
            || !LadderBundleService.TryParseVersionCore(minimumVersion, out var minimum))
        {
            return true;
        }

        var loaderPath = Path.Combine(installDirectory, LoaderExecutableName);
        if (!File.Exists(loaderPath))
        {
            return false;
        }

        var installed = D2RLoaderService.ReadFileVersion(loaderPath);
        return LadderBundleService.TryParseVersionCore(installed, out var current) && current >= minimum;
    }

    internal static void ExtractArchive(
        string archivePath,
        string destinationDirectory,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(destinationDirectory);
        var destinationRoot = Path.GetFullPath(destinationDirectory)
                              + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        ZipPermissionSanitizer.StripUnixPermissions(archivePath);
        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var entryPath = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            var destinationPath = Path.GetFullPath(Path.Combine(destinationRoot, entryPath));
            if (!destinationPath.StartsWith(destinationRoot, comparison))
            {
                throw new InvalidDataException($"The archive contains an unsafe path: {entry.FullName}");
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destinationPath);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            entry.ExtractToFile(destinationPath, overwrite: true);
        }
    }

    internal static void InstallExtractedFiles(
        string stagingDirectory,
        string installDirectory,
        CancellationToken cancellationToken = default,
        string executableName = LoaderExecutableName)
    {
        var loaderCandidates = Directory.GetFiles(
            stagingDirectory,
            executableName,
            SearchOption.AllDirectories);
        if (loaderCandidates.Length != 1)
        {
            throw new InvalidDataException(
                $"Expected one {executableName} in the downloaded archive, but found {loaderCandidates.Length}.");
        }

        var sourceRoot = Path.GetDirectoryName(loaderCandidates[0])!;
        var files = Directory.GetFiles(sourceRoot, "*", SearchOption.AllDirectories)
            .OrderBy(path => string.Equals(Path.GetFileName(path), executableName, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        foreach (var sourcePath in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var relativePath = Path.GetRelativePath(sourceRoot, sourcePath);
            var destinationPath = Path.Combine(installDirectory, relativePath);
            if (File.Exists(destinationPath) && IsUserManagedLoaderPath(relativePath))
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            File.Copy(sourcePath, destinationPath, overwrite: true);
        }
    }

    private static bool IsUserManagedLoaderPath(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/');
        return normalized.StartsWith("d2rloader/config/", StringComparison.OrdinalIgnoreCase)
               || normalized.StartsWith("d2rloader/plugins/", StringComparison.OrdinalIgnoreCase)
               || normalized.StartsWith("d2rloader/patches/", StringComparison.OrdinalIgnoreCase)
               || normalized.StartsWith("rl/config/", StringComparison.OrdinalIgnoreCase)
               || normalized.StartsWith("rl/plugins/", StringComparison.OrdinalIgnoreCase)
               || normalized.StartsWith("rl/patches/", StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed record D2RLoaderVersionResponse(
        [property: JsonPropertyName("version")] string? Version);
}
