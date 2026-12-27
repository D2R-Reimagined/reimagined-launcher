using ReimaginedLauncher.HttpClients;
using ReimaginedLauncher.HttpClients.Models;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace ReimaginedLauncher.Utilities;

public enum LadderBlockerKind
{
    Other,
    GameVersionMismatch,
    LauncherUpdateRequired,
    UntrustedSigningKey,
    NoTrustedLoader,
    LegacyBundle,
    NoActiveBundle,
    InvalidInstallDirectory
}

public sealed record LadderBlocker(
    LadderBlockerKind Kind,
    string Message,
    string? RequiredVersion = null,
    string? InstalledVersion = null);

public sealed record LadderBundleReadiness(
    bool IsReady,
    bool CanRepair,
    string Status,
    IReadOnlyList<string> Problems,
    bool IsInstalled = false,
    bool RequiresBundleRepair = true,
    IReadOnlyList<LadderBlocker>? Blockers = null)
{
    public IReadOnlyList<LadderBlocker> ActiveBlockers => Blockers ?? [];
}

/// <summary>
/// Percentage is null for steps that cannot report one. Callers should fall
/// back to an indeterminate indicator rather than showing zero.
/// </summary>
public sealed record LadderBundleProgress(
    string Message,
    double? Percentage = null,
    string? Details = null);

internal sealed record InstalledLadderBundleState(
    Guid BundleId,
    int Revision,
    string ArtifactSha256,
    string ManifestSha256,
    string ManifestBase64,
    string ManifestSignature,
    IReadOnlyList<InstalledLadderBundleFile> Files,
    DateTimeOffset InstalledAtUtc);

internal sealed record InstalledLadderBundleFile(string TargetPath, string Sha256, long SizeBytes);

internal sealed record DownloadedLadderBundle(
    LadderBundleManifest Manifest,
    byte[] ManifestBytes,
    byte[] ArchiveBytes);

internal sealed record LadderBundleManifest(
    int SchemaVersion,
    Guid BundleId,
    Guid LadderId,
    int Revision,
    DateTimeOffset CreatedAtUtc,
    LadderBundleCompatibility Compatibility,
    IReadOnlyList<LadderBundleManifestFile> Files,
    IReadOnlyList<LadderBundlePlugin>? Plugins = null);

public sealed class LadderBundleService(
    ReimaginedApiHttpClient apiClient,
    D2RLoaderInstallerService loaderInstaller)
{
    internal const string LegacyBundleMessage = "This ladder needs a complete signed mod package (schema 2 or newer). Ask the ladder administrator to publish a new package.";
    private const long MaxManifestBytes = 8L * 1024 * 1024;
    internal const long MaxBundleBytes = LadderBundleDownloader.MaxBundleBytes;
    private const long MaxBundleFileBytes = 256L * 1024 * 1024;
    private const long MaxBundleUncompressedBytes = 4L * 1024 * 1024 * 1024;
    private const int MaxBundleFiles = 20_000;
    private const string StateFileName = "isolated-ladder-bundle-state.json";
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    /// <summary>
    /// Test seam for signing with a throwaway key. Nothing in the application
    /// sets this, so a shipped launcher only ever trusts the keys it carries.
    /// </summary>
    internal static string? TrustedKeyOverridePem { get; set; }

    /// <summary>
    /// Test seam for simulating installed D2R.exe versions without crafting PE version resources.
    /// </summary>
    internal static Func<string, string?>? GameVersionReaderOverride { get; set; }

    public async Task<LadderBundleReadiness> GetReadinessAsync(
        string? installDirectory,
        LadderBundleResponse? bundle,
        CancellationToken cancellationToken = default,
        IReadOnlyList<LadderAllowedExtensionResponse>? allowedExtensions = null,
        IReadOnlySet<Guid>? selectedExtensionIds = null,
        LadderD2RLoaderResponse? requiredLoader = null,
        LadderLoaderType loaderType = LadderLoaderType.D2RLoader)
    {
        if (bundle is null)
        {
            const string message = "The ladder is using its legacy extension policy.";
            return new LadderBundleReadiness(
                false,
                false,
                "Not Yet Available",
                [message],
                Blockers: [new LadderBlocker(LadderBlockerKind.NoActiveBundle, message)]);
        }

        if (bundle.SchemaVersion < 2)
            return new LadderBundleReadiness(
                false,
                false,
                LegacyBundleMessage,
                [LegacyBundleMessage],
                Blockers: [new LadderBlocker(LadderBlockerKind.LegacyBundle, LegacyBundleMessage)]);

        var normalized = InstallDirectoryValidator.NormalizeInstallDirectory(installDirectory);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            const string message = "The install directory is unavailable.";
            return new LadderBundleReadiness(
                false,
                false,
                "Select a valid D2R installation.",
                [message],
                Blockers: [new LadderBlocker(LadderBlockerKind.InvalidInstallDirectory, message)]);
        }

        var blockers = new List<LadderBlocker>();
        var problems = await GetCompatibilityProblemsAsync(normalized, bundle, requiredLoader, cancellationToken, loaderType, blockers);
        if (!TryLoadTrustedKey(bundle.SigningKeyId, out var readinessKey, out var keyProblem))
        {
            problems.Add(keyProblem!);
            blockers.Add(new LadderBlocker(LadderBlockerKind.UntrustedSigningKey, keyProblem!));
        }
        else
        {
            readinessKey.Dispose();
        }

        var state = await ReadStateAsync(normalized, cancellationToken);
        var bundleDeclaresRootModInfo = bundle.Files.Any(file =>
            string.Equals(file.TargetPath, "mods/Reimagined/Reimagined.mpq/modinfo.json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(file.TargetPath, "mods/Reimagined/modinfo.json", StringComparison.OrdinalIgnoreCase));
        var hasMpqFiles = bundle.Files.Any(file =>
            file.TargetPath.StartsWith("mods/Reimagined/Reimagined.mpq/", StringComparison.OrdinalIgnoreCase));
        var isInstalled = state is not null
                          && Directory.Exists(ModInstallationPaths.LadderModRoot(normalized))
                          && (!hasMpqFiles || Directory.Exists(Path.Combine(ModInstallationPaths.LadderModRoot(normalized), ModInstallationPaths.LadderModName + ".mpq")))
                          && (!bundleDeclaresRootModInfo || ModInstallationPaths.FindLadderModInfo(normalized) is not null)
                          && bundle.Files.Any(file => File.Exists(ResolveTargetPath(normalized, file.TargetPath)));
        if (!isInstalled)
        {
            problems.Add("Ladder bundle is not downloaded.");
        }
        else if (state!.BundleId != bundle.Id
                 || state.Revision != bundle.Revision
                 || !string.Equals(state.ArtifactSha256, bundle.ArtifactSha256, StringComparison.OrdinalIgnoreCase)
                 || !string.Equals(state.ManifestSha256, bundle.ManifestSha256, StringComparison.OrdinalIgnoreCase))
        {
            problems.Add($"Installed bundle r{state.Revision} does not match active bundle r{bundle.Revision}.");
        }
        else
        {
            var manifestProblem = VerifyInstalledManifest(state, bundle);
            if (manifestProblem is not null)
            {
                problems.Add(manifestProblem);
                if (manifestProblem.StartsWith("No trusted", StringComparison.Ordinal)
                    && blockers.All(blocker => blocker.Kind != LadderBlockerKind.UntrustedSigningKey))
                {
                    blockers.Add(new LadderBlocker(LadderBlockerKind.UntrustedSigningKey, manifestProblem));
                }
            }

            var stateMatchesDescriptor = state.Files.Count == bundle.Files.Count
                                         && bundle.Files.All(expected => state.Files.Any(installed =>
                                             string.Equals(installed.TargetPath, expected.TargetPath, StringComparison.OrdinalIgnoreCase)
                                             && string.Equals(installed.Sha256, expected.Sha256, StringComparison.OrdinalIgnoreCase)
                                             && installed.SizeBytes == expected.SizeBytes));
            if (!stateMatchesDescriptor)
            {
                problems.Add("The installed ladder bundle state does not match the signed API descriptor.");
            }

            foreach (var file in bundle.Files)
            {
                // The downloaded payload is verified, but the installed loot filter belongs to the player.
                if (LadderRuntimeFileService.IsPlayerFilterPath(file.TargetPath)) continue;

                var path = ResolveTargetPath(normalized, file.TargetPath);
                if (!File.Exists(path))
                {
                    if (bundle.SchemaVersion >= 2 || file.IsRequired)
                    {
                        problems.Add($"{file.TargetPath} is missing.");
                    }
                    continue;
                }

                var info = new FileInfo(path);
                var currentMatches = info.Length == file.SizeBytes
                                     && string.Equals(
                                         await Sha256Async(path, cancellationToken),
                                         file.Sha256,
                                         StringComparison.OrdinalIgnoreCase);
                if (!currentMatches
                    && !await RuntimeBaselineMatchesAsync(normalized, file, cancellationToken))
                {
                    problems.Add($"{file.TargetPath} was modified after installation.");
                }
            }

            if (bundle.SchemaVersion >= 2)
            {
                var expectedPaths = bundle.Files
                    .Select(file => file.TargetPath)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var path in EnumerateInstalledModFiles(normalized))
                {
                    var relativePath = ModInstallationPaths.ToSignedPath(Path.GetRelativePath(normalized, path));
                    if (!expectedPaths.Contains(relativePath)
                        && !(allowedExtensions is not null && LadderOptionalExtensionService.IsExtensionPath(relativePath))
                        && !LadderRuntimeFileService.IsGeneratedRuntimePath(relativePath))
                    {
                        problems.Add($"{relativePath} is not declared by the signed ladder package.");
                    }
                }
            }
        }

        var requiresBundleRepair = problems.Count > 0;
        if (allowedExtensions is not null)
            problems.AddRange(await LadderOptionalExtensionService.GetProblemsAsync(
                normalized, bundle, allowedExtensions, selectedExtensionIds ?? new HashSet<Guid>(), cancellationToken));

        if (problems.Count == 0)
        {
            return new LadderBundleReadiness(
                true,
                true,
                $"Signed ladder bundle r{bundle.Revision} is installed and verified ({bundle.Files.Count} files).",
                [],
                IsInstalled: true,
                RequiresBundleRepair: false);
        }

        // D2RLoader, D2RCore and the mod are all things the launcher can fetch,
        // so they are repair work, not dead ends. What is left blocks because
        // nothing here can fix it: the player's game build is Blizzard's, the
        // launcher cannot replace itself mid-check, and a missing signing key
        // means this launcher build shipped wrong.
        var canRepair = blockers.Count == 0;
        var status = !isInstalled && canRepair
            ? "Ladder bundle is not downloaded."
            : !canRepair
                ? string.Join(" ", blockers.Select(blocker => blocker.Message))
                : string.Join(" ", problems);
        return new LadderBundleReadiness(false, canRepair, status, problems, isInstalled, requiresBundleRepair, blockers);
    }

    public async Task InstallOrRepairAsync(
        string? installDirectory,
        LadderBundleResponse bundle,
        IProgress<LadderBundleProgress>? progress = null,
        CancellationToken cancellationToken = default,
        LadderD2RLoaderResponse? requiredLoader = null,
        LadderLoaderType loaderType = LadderLoaderType.D2RLoader)
    {
        if (bundle.SchemaVersion < 2) throw new InvalidDataException(LegacyBundleMessage);
        var normalized = InstallDirectoryValidator.NormalizeInstallDirectory(installDirectory)
            ?? throw new InvalidOperationException("Select a valid D2R installation before installing a ladder bundle.");
        var compatibilityProblems = await GetCompatibilityProblemsAsync(normalized, bundle, requiredLoader, cancellationToken, loaderType);
        if (compatibilityProblems.Count > 0)
        {
            await InstallPrerequisitesAsync(normalized, bundle, requiredLoader, compatibilityProblems, progress, cancellationToken, loaderType);
            compatibilityProblems = await GetCompatibilityProblemsAsync(normalized, bundle, requiredLoader, cancellationToken, loaderType);
        }
        var preInstallProblems = compatibilityProblems
            .Where(problem => !problem.StartsWith("Reimagined mod", StringComparison.Ordinal))
            .ToArray();
        if (preInstallProblems.Length > 0)
        {
            throw new InvalidOperationException(string.Join(" ", preInstallProblems));
        }

        if (await TryInstallChangedFilesAsync(normalized, bundle, progress, cancellationToken))
        {
            await VerifyInstalledAsync(normalized, bundle, requiredLoader, cancellationToken, loaderType);
            return;
        }

        var archiveCachePath = GetArchiveCachePath(normalized, bundle)
            ?? throw new InvalidDataException("The ladder bundle has an invalid download size or hash.");
        var hasCachedArchive = await HasVerifiedCachedArchiveAsync(archiveCachePath, bundle, cancellationToken);
        if (!hasCachedArchive)
        {
            var downloadMessage = $"Downloading signed ladder package r{bundle.Revision}...";
            progress?.Report(new LadderBundleProgress(
                downloadMessage,
                0,
                $"0 B / {FormatBytes(bundle.ArtifactSizeBytes)} | 0%"));
            await apiClient.DownloadLadderBundleToFileAsync(
                bundle,
                archiveCachePath,
                new Progress<LadderBundleDownloadProgress>(update => progress?.Report(new LadderBundleProgress(
                    downloadMessage,
                    update.Percentage,
                    FormatDownloadDetails(update)))),
                cancellationToken);
            var archiveInfo = new FileInfo(archiveCachePath);
            if (!archiveInfo.Exists
                || archiveInfo.Length != bundle.ArtifactSizeBytes
                || !string.Equals(
                    await Sha256Async(archiveCachePath, cancellationToken),
                    bundle.ArtifactSha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The downloaded ladder bundle failed its archive SHA-256 check.");
            }
        }
        else
        {
            progress?.Report(new LadderBundleProgress("Using the verified cached ladder package..."));
        }

        progress?.Report(new LadderBundleProgress("Verifying ladder package signature and contents..."));
        var (manifest, manifestBytes) = VerifyArchiveFile(bundle, archiveCachePath);
        progress?.Report(new LadderBundleProgress("Installing ladder package..."));
        await InstallVerifiedAsync(normalized, bundle, manifest, manifestBytes,
            (stagingRoot, token) => StageVerifiedFilesAsync(stagingRoot, archiveCachePath, manifest, token), cancellationToken);
        await VerifyInstalledAsync(normalized, bundle, requiredLoader, cancellationToken, loaderType);
    }

    private async Task VerifyInstalledAsync(
        string installDirectory,
        LadderBundleResponse bundle,
        LadderD2RLoaderResponse? requiredLoader,
        CancellationToken cancellationToken,
        LadderLoaderType loaderType = LadderLoaderType.D2RLoader)
    {
        var readiness = await GetReadinessAsync(installDirectory, bundle, cancellationToken,
            requiredLoader: requiredLoader, loaderType: loaderType);
        if (!readiness.IsReady)
        {
            throw new InvalidDataException("The installed ladder bundle did not pass final verification: " + readiness.Status);
        }

        LaunchDiagnostics.Log($"Installed signed ladder bundle {bundle.Id} revision {bundle.Revision}.");
    }

    /// <summary>
    /// A file the changed-files install could not stage. Nothing has been
    /// swapped yet when this is thrown, so the whole archive can still be used.
    /// </summary>
    private sealed class ChangedFilesUnavailableException(string message, Exception? inner = null)
        : Exception(message, inner);

    /// <summary>
    /// Most releases change a few plugins of a mod measured in gigabytes. When
    /// the revision offers its files one by one and this install already holds
    /// most of them, only the rest are downloaded and everything else is copied
    /// from the install, then installed through the same staging and swap as an
    /// archive. Every file is checked against the signed manifest either way.
    /// Returns false, having changed nothing, whenever the archive is the
    /// better or the only way.
    /// </summary>
    private async Task<bool> TryInstallChangedFilesAsync(
        string installDirectory,
        LadderBundleResponse bundle,
        IProgress<LadderBundleProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(bundle.FilesPath)
            || HasCachedPackage(installDirectory, bundle)
            || !Directory.Exists(ModInstallationPaths.LadderModRoot(installDirectory)))
            return false;

        var objectsRoot = Path.Combine(installDirectory, ".reimagined-launcher", "ladder-bundles",
            "files-" + Guid.NewGuid().ToString("N")[..8]);
        var installing = false;
        try
        {
            progress?.Report(new LadderBundleProgress("Checking which ladder files changed..."));
            var present = await FindInstalledCopiesAsync(installDirectory, bundle, cancellationToken);
            var unique = bundle.Files.DistinctBy(file => file.Sha256.ToUpperInvariant()).ToArray();
            var missing = unique.Where(file => !present.ContainsKey(file.Sha256.ToUpperInvariant())).ToArray();
            var missingBytes = missing.Sum(file => file.SizeBytes);
            // Past half of the package, one archive costs about the same bytes
            // in far fewer requests.
            if (missingBytes * 2 > unique.Sum(file => file.SizeBytes))
            {
                LaunchDiagnostics.Log($"Ladder bundle r{bundle.Revision}: {missing.Length} of {unique.Length} files changed; downloading the whole package.");
                return false;
            }

            var manifestBytes = await apiClient.GetLadderBundleManifestAsync(bundle, cancellationToken);
            // The descriptor's file list, which chose what is missing, is held
            // to the signed one here.
            var manifest = VerifyManifest(bundle, manifestBytes, bundle.ManifestSignature);
            await DownloadMissingFilesAsync(bundle, missing, missingBytes, objectsRoot, progress, cancellationToken);

            progress?.Report(new LadderBundleProgress("Installing ladder package..."));
            installing = true;
            await InstallVerifiedAsync(installDirectory, bundle, manifest, manifestBytes,
                (stagingRoot, token) => StageChangedFilesAsync(stagingRoot, manifest, present, objectsRoot, token),
                cancellationToken);
            LaunchDiagnostics.Log($"Ladder bundle r{bundle.Revision}: downloaded {missing.Length} changed files ({FormatBytes(missingBytes)}); {unique.Length - missing.Length} came from the install.");
            return true;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
                                          && (!installing || exception is ChangedFilesUnavailableException))
        {
            LaunchDiagnostics.Log($"Ladder bundle r{bundle.Revision}: changed-files install unavailable ({exception.Message}); downloading the whole package.");
            return false;
        }
        finally
        {
            try
            {
                if (Directory.Exists(objectsRoot)) Directory.Delete(objectsRoot, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                LaunchDiagnostics.Log($"Could not remove ladder file download folder: {exception.Message}");
            }
        }
    }

    /// <summary>
    /// Where this install already holds each signed file, by SHA-256: the
    /// installed copy, or the baseline of a file the game rewrites at runtime.
    /// </summary>
    private static async Task<Dictionary<string, string>> FindInstalledCopiesAsync(
        string installDirectory,
        LadderBundleResponse bundle,
        CancellationToken cancellationToken)
    {
        var present = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in bundle.Files)
        {
            var sha256 = file.Sha256.ToUpperInvariant();
            if (present.ContainsKey(sha256)) continue;
            var installed = ResolveTargetPath(installDirectory, file.TargetPath);
            var candidates = LadderRuntimeFileService.IsMutableSignedPath(file.TargetPath)
                ? new[] { installed, LadderRuntimeFileService.GetBaselinePath(installDirectory, installed) }
                : new[] { installed };
            foreach (var candidate in candidates)
            {
                if (!File.Exists(candidate) || new FileInfo(candidate).Length != file.SizeBytes) continue;
                if (!string.Equals(await Sha256Async(candidate, cancellationToken), sha256, StringComparison.OrdinalIgnoreCase)) continue;
                present[sha256] = candidate;
                break;
            }
        }

        return present;
    }

    private async Task DownloadMissingFilesAsync(
        LadderBundleResponse bundle,
        IReadOnlyList<LadderBundleManifestFile> missing,
        long missingBytes,
        string objectsRoot,
        IProgress<LadderBundleProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (missing.Count == 0) return;
        var links = new Dictionary<string, LadderBundleFileLink>(StringComparer.Ordinal);
        foreach (var link in await apiClient.GetLadderBundleFileLinksAsync(
                     bundle, missing.Select(file => file.Sha256.ToUpperInvariant()).ToArray(), cancellationToken))
            links.TryAdd(link.Sha256.ToUpperInvariant(), link);
        if (missing.Any(file => !links.ContainsKey(file.Sha256.ToUpperInvariant())))
            throw new InvalidDataException("The API did not offer every changed ladder file.");

        var message = missing.Count == 1
            ? $"Downloading 1 changed ladder file for r{bundle.Revision}..."
            : $"Downloading {missing.Count:N0} changed ladder files for r{bundle.Revision}...";
        long received = 0;
        var watch = Stopwatch.StartNew();
        void Report()
        {
            var bytes = Math.Max(0, Interlocked.Read(ref received));
            var speed = bytes / Math.Max(.001, watch.Elapsed.TotalSeconds);
            progress?.Report(new LadderBundleProgress(message,
                Math.Clamp(bytes * 100d / Math.Max(1, missingBytes), 0, 100),
                FormatDownloadDetails(new LadderBundleDownloadProgress(bytes, missingBytes,
                    Math.Clamp(bytes * 100d / Math.Max(1, missingBytes), 0, 100), speed,
                    speed > 0 && bytes < missingBytes ? TimeSpan.FromSeconds((missingBytes - bytes) / speed) : null))));
        }

        Report();
        var transfer = Parallel.ForEachAsync(missing,
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = cancellationToken },
            async (file, token) =>
            {
                var sha256 = file.Sha256.ToUpperInvariant();
                await apiClient.DownloadLadderBundleFileAsync(links[sha256], file.SizeBytes,
                    Path.Combine(objectsRoot, sha256), count => Interlocked.Add(ref received, count), token);
            });
        while (!transfer.IsCompleted)
        {
            await Task.WhenAny(transfer, Task.Delay(250, CancellationToken.None));
            Report();
        }

        await transfer;
    }

    private static async Task StageChangedFilesAsync(
        string stagingRoot,
        LadderBundleManifest manifest,
        IReadOnlyDictionary<string, string> present,
        string objectsRoot,
        CancellationToken cancellationToken)
    {
        foreach (var file in manifest.Files)
        {
            var sha256 = file.Sha256.ToUpperInvariant();
            var source = present.TryGetValue(sha256, out var installed) ? installed : Path.Combine(objectsRoot, sha256);
            var staged = ResolveUnderRoot(stagingRoot, file.TargetPath);
            Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
            try
            {
                await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
                    81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }

                await output.FlushAsync(cancellationToken);
                // An installed copy can change between the check and this copy.
                if (output.Length != file.SizeBytes
                    || !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), sha256, StringComparison.OrdinalIgnoreCase))
                    throw new ChangedFilesUnavailableException($"{file.TargetPath} changed while the update was being staged.");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new ChangedFilesUnavailableException($"{file.TargetPath} could not be staged: {exception.Message}", exception);
            }
        }
    }

    private static string FormatDownloadDetails(LadderBundleDownloadProgress progress)
    {
        var details = $"{FormatBytes(progress.BytesReceived)} / {FormatBytes(progress.TotalBytes)}"
                      + $" | {progress.Percentage:0.0}%"
                      + $" | {FormatBytes(progress.BytesPerSecond)}/s";
        if (progress.EstimatedTimeRemaining is { } remaining)
        {
            details += $" | {FormatRemainingTime(remaining)} remaining";
        }

        return details;
    }

    private static string? GetArchiveCachePath(string installDirectory, LadderBundleResponse bundle)
    {
        if (bundle.ArtifactSha256.Length != 64 || bundle.ArtifactSha256.Any(character => !Uri.IsHexDigit(character)))
            return null;

        return Path.Combine(
            installDirectory,
            ".reimagined-launcher",
            "ladder-bundles",
            "downloads",
            bundle.ArtifactSha256.ToUpperInvariant() + ".zip");
    }

    internal static bool HasCachedPackage(string? installDirectory, LadderBundleResponse bundle)
    {
        if (string.IsNullOrWhiteSpace(installDirectory)) return false;
        var path = GetArchiveCachePath(installDirectory, bundle);
        return path is not null && File.Exists(path) && new FileInfo(path).Length == bundle.ArtifactSizeBytes;
    }

    private static async Task<bool> HasVerifiedCachedArchiveAsync(
        string archiveCachePath,
        LadderBundleResponse bundle,
        CancellationToken cancellationToken)
    {
        if (bundle.ArtifactSizeBytes is <= 0 or > MaxBundleBytes
            || !File.Exists(archiveCachePath)
            || new FileInfo(archiveCachePath).Length != bundle.ArtifactSizeBytes)
            return false;

        return string.Equals(
            await Sha256Async(archiveCachePath, cancellationToken),
            bundle.ArtifactSha256,
            StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatBytes(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        var value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.0} {units[unit]}";
    }

    private static string FormatRemainingTime(TimeSpan remaining)
    {
        if (remaining < TimeSpan.FromSeconds(1))
        {
            return "less than a second";
        }

        if (remaining < TimeSpan.FromMinutes(1))
        {
            return $"{Math.Ceiling(remaining.TotalSeconds):0} sec";
        }

        if (remaining < TimeSpan.FromHours(1))
        {
            return $"{(int)remaining.TotalMinutes} min {remaining.Seconds} sec";
        }

        return $"{(int)remaining.TotalHours} hr {remaining.Minutes} min";
    }

    public static bool CanSupplyApproval(
        LadderBundleResponse? bundle,
        string fileName,
        string sha256,
        D2RLoaderExtensionKind kind)
    {
        return bundle?.Files.Any(file =>
            file.Kind == kind
            && string.Equals(file.FileName, fileName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(file.Sha256, sha256.Trim(), StringComparison.OrdinalIgnoreCase)) == true
            || bundle?.Plugins.Any(plugin =>
                kind == D2RLoaderExtensionKind.Plugin
                && string.Equals(plugin.FileName, fileName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(plugin.Sha256, sha256.Trim(), StringComparison.OrdinalIgnoreCase)) == true;
    }

    public static string LauncherVersion =>
        typeof(LadderBundleService).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    internal static DownloadedLadderBundle VerifyArchive(LadderBundleResponse bundle, byte[] archiveBytes)
    {
        using var bundleStream = new MemoryStream(archiveBytes, writable: false);
        var (manifest, manifestBytes) = VerifyArchiveStream(bundle, bundleStream);
        return new DownloadedLadderBundle(manifest, manifestBytes, archiveBytes);
    }

    internal static (LadderBundleManifest Manifest, byte[] ManifestBytes) VerifyArchiveFile(
        LadderBundleResponse bundle,
        string archivePath)
    {
        using var bundleStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, FileOptions.SequentialScan);
        return VerifyArchiveStream(bundle, bundleStream);
    }

    internal static (LadderBundleManifest Manifest, byte[] ManifestBytes) VerifyArchiveStream(
        LadderBundleResponse bundle,
        Stream bundleStream)
    {
        if (bundleStream.Length > MaxBundleBytes)
        {
            throw new InvalidDataException("The ladder bundle exceeds the 2 GiB limit.");
        }

        using var archive = new ZipArchive(bundleStream, ZipArchiveMode.Read, leaveOpen: true);
        var manifestEntry = archive.GetEntry("manifest.json")
            ?? throw new InvalidDataException("The ladder bundle does not contain manifest.json.");
        var signatureEntry = archive.GetEntry("manifest.sig")
            ?? throw new InvalidDataException("The ladder bundle does not contain manifest.sig.");
        if (manifestEntry.Length is <= 0 or > MaxManifestBytes || signatureEntry.Length is <= 0 or > 4096)
        {
            throw new InvalidDataException("The ladder bundle manifest or signature has an invalid size.");
        }

        var manifestBytes = ReadEntry(manifestEntry, MaxManifestBytes);
        var signatureText = Encoding.ASCII.GetString(ReadEntry(signatureEntry, 4096)).Trim();
        var manifest = VerifyManifest(bundle, manifestBytes, signatureText);

        var expectedEntries = manifest.Files.Select(file => file.ArchivePath).ToHashSet(StringComparer.Ordinal);
        expectedEntries.Add("manifest.json");
        expectedEntries.Add("manifest.sig");
        var actualEntries = archive.Entries
            .Where(entry => !entry.FullName.EndsWith("/", StringComparison.Ordinal))
            .Select(entry => entry.FullName)
            .ToArray();
        if (actualEntries.Length != expectedEntries.Count
            || actualEntries.Any(entry => !expectedEntries.Contains(entry)))
        {
            throw new InvalidDataException("The ladder bundle contains files not declared by its signed manifest.");
        }

        foreach (var file in manifest.Files)
        {
            var entry = archive.GetEntry(file.ArchivePath)
                ?? throw new InvalidDataException($"The ladder bundle is missing {file.ArchivePath}.");
            if (entry.Length != file.SizeBytes)
            {
                throw new InvalidDataException($"{file.FileName} has an invalid size.");
            }

            var currentHash = HashEntry(entry, MaxBundleFileBytes);
            if (!string.Equals(
                    currentHash,
                    file.Sha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"{file.FileName} failed its signed SHA-256 check.");
            }

        }

        return (manifest, manifestBytes);
    }

    /// <summary>
    /// Checks the manifest bytes against the descriptor and the signature
    /// against a trusted key, and every file it declares for a safe path, size
    /// and hash format. What the files contain is the caller's to check.
    /// </summary>
    private static LadderBundleManifest VerifyManifest(LadderBundleResponse bundle, byte[] manifestBytes, string signatureText)
    {
        if (manifestBytes.LongLength is <= 0 or > MaxManifestBytes)
        {
            throw new InvalidDataException("The ladder bundle manifest has an invalid size.");
        }

        var manifestHash = Convert.ToHexString(SHA256.HashData(manifestBytes));
        if (!string.Equals(manifestHash, bundle.ManifestSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The ladder bundle manifest SHA-256 does not match the API descriptor.");
        }

        if (!string.Equals(signatureText, bundle.ManifestSignature, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The ladder bundle signature does not match the API descriptor.");
        }

        if (!TryLoadTrustedKey(bundle.SigningKeyId, out var publicKey, out var keyProblem))
        {
            throw new InvalidDataException(keyProblem);
        }

        using (publicKey)
        {
            if (!publicKey.VerifyData(manifestBytes, Convert.FromBase64String(signatureText), HashAlgorithmName.SHA256))
            {
                throw new InvalidDataException("The ladder bundle manifest signature is invalid.");
            }
        }

        var manifest = JsonSerializer.Deserialize<LadderBundleManifest>(manifestBytes, JsonOptions)
            ?? throw new InvalidDataException("The ladder bundle manifest could not be parsed.");
        ValidateManifestDescriptor(bundle, manifest);

        if (manifest.Files.Count is <= 0 or > MaxBundleFiles)
        {
            throw new InvalidDataException("The ladder bundle contains an invalid number of managed files.");
        }

        var targetPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalUncompressedBytes = 0;
        foreach (var file in manifest.Files)
        {
            ValidateManagedFile(file);
            if (!targetPaths.Add(ModInstallationPaths.ToLadderPath(file.TargetPath)))
            {
                throw new InvalidDataException($"The ladder bundle declares {file.TargetPath} more than once.");
            }
            if (file.SizeBytes is < 0 or > MaxBundleFileBytes)
            {
                throw new InvalidDataException($"{file.FileName} has an invalid size.");
            }

            totalUncompressedBytes = checked(totalUncompressedBytes + file.SizeBytes);
            if (totalUncompressedBytes > MaxBundleUncompressedBytes)
            {
                throw new InvalidDataException("The ladder bundle expands beyond the 4 GiB limit.");
            }
        }

        return manifest;
    }

    /// <summary>
    /// <paramref name="stageFiles"/> writes every file of the verified
    /// <paramref name="manifest"/> under the staging root it is given; the swap,
    /// backup and rollback are the same however the files got there.
    /// </summary>
    private static async Task InstallVerifiedAsync(
        string installDirectory,
        LadderBundleResponse bundle,
        LadderBundleManifest manifest,
        byte[] manifestBytes,
        Func<string, CancellationToken, Task> stageFiles,
        CancellationToken cancellationToken)
    {
        var managementRoot = Path.Combine(installDirectory, ".reimagined-launcher", "ladder-bundles");
        var transactionId = DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..8];
        var stagingRoot = Path.Combine(managementRoot, "staging-" + transactionId);
        var backupRoot = Path.Combine(managementRoot, "backups", transactionId);
        Directory.CreateDirectory(stagingRoot);
        Directory.CreateDirectory(backupRoot);

        var previous = await ReadStateAsync(installDirectory, cancellationToken);
        var modRoot = ModInstallationPaths.LadderModRoot(installDirectory);
        var stagedModRoot = Path.Combine(stagingRoot, "mods", "Reimagined");
        var backupModRoot = Path.Combine(backupRoot, "Reimagined");
        var backedUp = false;
        var installed = false;
        DirectoryContentTransaction? contentTransaction = null;
        try
        {
            await stageFiles(stagingRoot, cancellationToken);

            if (!Directory.Exists(stagedModRoot))
            {
                throw new InvalidDataException("The ladder package did not stage a Reimagined mod directory.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(modRoot)!);
            if (Directory.Exists(modRoot)) CarryOverPlayerFiles(modRoot, stagedModRoot, bundle);
            var stagedMpq = Path.Combine(stagedModRoot, "Reimagined.mpq");
            if (Directory.Exists(stagedMpq))
                Directory.Move(stagedMpq, Path.Combine(stagedModRoot, ModInstallationPaths.LadderModName + ".mpq"));
            else if (File.Exists(stagedMpq))
                File.Move(stagedMpq, Path.Combine(stagedModRoot, ModInstallationPaths.LadderModName + ".mpq"));
            if (Directory.Exists(modRoot))
            {
                try
                {
                    Directory.Move(modRoot, backupModRoot);
                    backedUp = true;
                }
                catch (Exception ex) when (OperatingSystem.IsWindows()
                    && ex is IOException or UnauthorizedAccessException
                    && (ex.HResult & 0xffff) is 5 or 32 or 33
                    && Directory.Exists(modRoot) && !Directory.Exists(backupModRoot))
                {
                    LaunchDiagnostics.Log("Ladder folder rename was blocked; installing verified contents in place with a full backup.");
                    contentTransaction = new DirectoryContentTransaction(stagedModRoot, modRoot, backupModRoot, cancellationToken);
                    contentTransaction.Apply();
                }
            }
            if (contentTransaction is null)
            {
                Directory.Move(stagedModRoot, modRoot);
                installed = true;
            }

            var state = new InstalledLadderBundleState(
                bundle.Id,
                bundle.Revision,
                bundle.ArtifactSha256,
                bundle.ManifestSha256,
                Convert.ToBase64String(manifestBytes),
                bundle.ManifestSignature,
                manifest.Files.Select(file => new InstalledLadderBundleFile(
                    file.TargetPath,
                    file.Sha256,
                    file.SizeBytes)).ToArray(),
                DateTimeOffset.UtcNow);
            await WriteStateAsync(installDirectory, state, cancellationToken);
            LadderRuntimeFileService.DeleteBaselines(installDirectory);
            // Each backup is a full mod copy; deleting dozens of them can take a
            // while, so keep it off the caller's (often the UI) thread.
            await Task.Run(() => PruneBackups(Path.Combine(managementRoot, "backups"), transactionId), CancellationToken.None);
        }
        catch (Exception failure)
        {
            var failures = new List<Exception> { failure };
            try
            {
                if (contentTransaction is not null) contentTransaction.Rollback();
                else
                {
                    if (installed && Directory.Exists(modRoot)) Directory.Delete(modRoot, recursive: true);
                    if (backedUp && Directory.Exists(backupModRoot)) Directory.Move(backupModRoot, modRoot);
                }
            }
            catch (Exception recovery) { failures.Add(recovery); }
            try
            {
                if (previous is null) DeleteState(installDirectory);
                else await WriteStateAsync(installDirectory, previous, CancellationToken.None);
            }
            catch (Exception recovery) { failures.Add(recovery); }
            if (failures.Count > 1)
                throw new AggregateException("Ladder installation failed; some files may require recovery from " + backupRoot, failures);
            if (contentTransaction is not null && failure is IOException or UnauthorizedAccessException)
                throw new IOException("Ladder installation stopped and previous files were restored. Close applications holding package files, check folder permissions, and retry. " + failure.Message, failure);
            throw;
        }
        finally
        {
            try
            {
                if (Directory.Exists(stagingRoot))
                {
                    Directory.Delete(stagingRoot, recursive: true);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                LaunchDiagnostics.Log($"Could not remove ladder bundle staging directory: {exception.Message}");
            }
        }
    }

    internal const int RetainedBackupCount = 3;

    /// <summary>
    /// The swap replaces the whole mod folder, so without this every install
    /// wipes the player's plugin settings and D2RLoader regenerates defaults.
    /// Only files the readiness check already tolerates come across, and never
    /// one the bundle ships: those (mod.toml and the force-shipped rule
    /// configs) must stay exactly the signed copy. Copied rather than moved so
    /// the backup stays a complete rollback image.
    /// </summary>
    private static void CarryOverPlayerFiles(string modRoot, string stagedModRoot, LadderBundleResponse bundle)
    {
        var bundleTargets = bundle.Files
            .Select(file => ModInstallationPaths.ToSignedPath(file.TargetPath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        foreach (var loaderFolder in new[] { "d2rloader", "rl" })
        {
            foreach (var folder in new[] { "config", "logs" })
            {
                var source = Path.Combine(modRoot, loaderFolder, folder);
                if (!Directory.Exists(source)
                    || (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
                    continue;

                foreach (var path in Directory.EnumerateFiles(source, "*", options))
                {
                    var relative = Path.GetRelativePath(modRoot, path).Replace('\\', '/');
                    var signedPath = "mods/Reimagined/" + relative;
                    var target = Path.Combine(stagedModRoot, relative.Replace('/', Path.DirectorySeparatorChar));
                    var playerFilter = LadderRuntimeFileService.IsPlayerFilterPath(signedPath);
                    if ((!playerFilter && (bundleTargets.Contains(signedPath) || File.Exists(target)))
                        || !LadderRuntimeFileService.IsGeneratedRuntimePath(signedPath))
                        continue;

                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(path, target, overwrite: playerFilter);
                }
            }

            var sourceLegacyFilter = Path.Combine(modRoot, loaderFolder, "config", "filter.json");
            var stagedFilterDir = Path.Combine(stagedModRoot, loaderFolder, "config", "filter");
            var stagedLegacyFilter = Path.Combine(stagedModRoot, loaderFolder, "config", "filter.json");
            var hasSourceLegacy = File.Exists(sourceLegacyFilter)
                                  && (File.GetAttributes(sourceLegacyFilter) & FileAttributes.ReparsePoint) == 0;
            if (!hasSourceLegacy
                && Directory.Exists(stagedFilterDir)
                && Directory.EnumerateFiles(stagedFilterDir, "*.json", SearchOption.TopDirectoryOnly).Any()
                && File.Exists(stagedLegacyFilter))
            {
                File.Delete(stagedLegacyFilter);
            }
        }
    }

    /// <summary>
    /// Keeps the newest <see cref="RetainedBackupCount"/> transaction folders
    /// (always including <paramref name="currentName"/>). Ladder bundle backups
    /// are whole mod copies, so unpruned they reach tens of gigabytes. A folder
    /// that cannot be deleted now is left for the next install.
    /// </summary>
    internal static void PruneBackups(string backupsRoot, string? currentName = null)
    {
        if (!Directory.Exists(backupsRoot)) return;

        var stale = new DirectoryInfo(backupsRoot).EnumerateDirectories()
            .Where(directory => (directory.Attributes & FileAttributes.ReparsePoint) == 0)
            .OrderByDescending(directory => string.Equals(directory.Name, currentName, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(directory => directory.LastWriteTimeUtc)
            .ThenByDescending(directory => directory.Name, StringComparer.Ordinal)
            .Skip(RetainedBackupCount);
        foreach (var directory in stale)
        {
            try
            {
                directory.Delete(recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                LaunchDiagnostics.Log($"Could not remove old ladder backup {directory.Name}: {exception.Message}");
            }
        }
    }

    private async Task InstallPrerequisitesAsync(
        string installDirectory,
        LadderBundleResponse bundle,
        LadderD2RLoaderResponse? requiredLoader,
        IReadOnlyList<string> problems,
        IProgress<LadderBundleProgress>? progress,
        CancellationToken cancellationToken,
        LadderLoaderType loaderType = LadderLoaderType.D2RLoader)
    {
        if (!problems.Any(problem => problem.StartsWith("D2RLoader", StringComparison.Ordinal)
                                     || problem.StartsWith("D2RCore", StringComparison.Ordinal)
                                     || problem.StartsWith("Reimagined Loader", StringComparison.Ordinal)))
        {
            return;
        }

        var loaderProgress = new Progress<D2RLoaderInstallProgress>(update =>
            progress?.Report(new LadderBundleProgress(update.Message, update.Percentage)));
        if (loaderType == LadderLoaderType.ReimaginedLoader)
        {
            if (!D2RLoaderInstallerService.IsValidPin(requiredLoader, LadderLoaderType.ReimaginedLoader))
            {
                throw new InvalidDataException("No trusted Reimagined Loader build is published for this ladder.");
            }
            await loaderInstaller.InstallPinnedAsync(
                installDirectory,
                requiredLoader!,
                (path, token) => apiClient.DownloadLadderD2RLoaderAsync(
                    bundle.LadderId, requiredLoader!, path, loaderProgress, token, LadderLoaderType.ReimaginedLoader),
                loaderProgress,
                cancellationToken,
                LadderLoaderType.ReimaginedLoader);
            return;
        }

        if (D2RLoaderInstallerService.IsValidPin(requiredLoader, LadderLoaderType.D2RLoader))
        {
            await loaderInstaller.InstallPinnedAsync(
                installDirectory,
                requiredLoader!,
                (path, token) => apiClient.DownloadLadderD2RLoaderAsync(
                    bundle.LadderId, requiredLoader!, path, loaderProgress, token, LadderLoaderType.D2RLoader),
                loaderProgress,
                cancellationToken,
                LadderLoaderType.D2RLoader);
        }
        else
        {
            if (D2RLoaderService.IsInstalled(installDirectory))
            {
                throw new InvalidOperationException(
                    $"D2RLoader {bundle.Compatibility.RequiredD2RLoaderVersion} or newer is required for this ladder, and automatic D2RLoader upgrades are disabled. Wait for a pinned loader build or update D2RLoader manually.");
            }

            progress?.Report(new LadderBundleProgress(
                $"Installing D2RLoader {bundle.Compatibility.RequiredD2RLoaderVersion}..."));
            await loaderInstaller.InstallAsync(
                installDirectory,
                loaderProgress,
                cancellationToken,
                bundle.Compatibility.RequiredD2RLoaderVersion);
        }
    }

    private static async Task<List<string>> GetCompatibilityProblemsAsync(
        string installDirectory,
        LadderBundleResponse bundle,
        LadderD2RLoaderResponse? pinnedLoader,
        CancellationToken cancellationToken,
        LadderLoaderType loaderType = LadderLoaderType.D2RLoader,
        List<LadderBlocker>? blockers = null)
    {
        var problems = new List<string>();
        if (TryParseVersionCore(bundle.Compatibility.MinimumLauncherVersion, out var requiredLauncher)
            && TryParseVersionCore(LauncherVersion, out var currentLauncher)
            && currentLauncher < requiredLauncher)
        {
            var message = $"Launcher {bundle.Compatibility.MinimumLauncherVersion} or newer is required; {LauncherVersion} is installed. Update the D2R Reimagined Launcher.";
            problems.Add(message);
            blockers?.Add(new LadderBlocker(
                LadderBlockerKind.LauncherUpdateRequired,
                message,
                bundle.Compatibility.MinimumLauncherVersion,
                LauncherVersion));
        }

        if (loaderType == LadderLoaderType.ReimaginedLoader)
        {
            var hostPath = Path.Combine(installDirectory, D2RLoaderInstallerService.ExecutableName(LadderLoaderType.ReimaginedLoader));
            if (pinnedLoader is null || !D2RLoaderInstallerService.IsValidPin(pinnedLoader, LadderLoaderType.ReimaginedLoader))
            {
                const string message = "No trusted Reimagined Loader build is published for this ladder.";
                problems.Add(message);
                blockers?.Add(new LadderBlocker(LadderBlockerKind.NoTrustedLoader, message));
            }
            else if ((await D2RLoaderInstallerService.GetPinnedMismatchesAsync(installDirectory, pinnedLoader, cancellationToken)).Count > 0)
            {
                problems.Add(!File.Exists(hostPath)
                    ? $"Reimagined Loader {pinnedLoader.Version} is required for this ladder and is not installed."
                    : $"Reimagined Loader {pinnedLoader.Version} files do not match this ladder's build.");
            }
        }
        else
        {
            var loaderPath = Path.Combine(installDirectory, "D2RLoader.exe");
            if (pinnedLoader is not null)
            {
                if (!D2RLoaderInstallerService.IsValidPin(pinnedLoader, LadderLoaderType.D2RLoader))
                {
                    const string message = "No trusted D2RLoader build is published for this ladder.";
                    problems.Add(message);
                    blockers?.Add(new LadderBlocker(LadderBlockerKind.NoTrustedLoader, message));
                }
                else if ((await D2RLoaderInstallerService.GetPinnedMismatchesAsync(installDirectory, pinnedLoader, cancellationToken)).Count > 0)
                {
                    var installedVersion = File.Exists(loaderPath) ? D2RLoaderService.ReadFileVersion(loaderPath) : null;
                    problems.Add(!File.Exists(loaderPath)
                        ? $"D2RLoader {pinnedLoader.Version} is required for this ladder and is not installed."
                        : string.Equals(installedVersion, pinnedLoader.Version, StringComparison.OrdinalIgnoreCase)
                            ? $"D2RLoader {pinnedLoader.Version} files do not match this ladder's build."
                            : $"D2RLoader {pinnedLoader.Version} is required for this ladder; {installedVersion ?? "unknown"} is installed.");
                }
            }

            if (!File.Exists(loaderPath))
            {
                if (pinnedLoader is null) problems.Add("D2RLoader is not installed.");
            }
            else
            {
                var loaderVersion = D2RLoaderService.ReadFileVersion(loaderPath);
                if (TryParseVersionCore(bundle.Compatibility.RequiredD2RLoaderVersion, out var requiredLoader)
                    && requiredLoader > new Version(0, 0, 0)
                    && (!TryParseVersionCore(loaderVersion, out var currentLoader) || currentLoader < requiredLoader))
                {
                    problems.Add($"D2RLoader {bundle.Compatibility.RequiredD2RLoaderVersion} or newer is required; {loaderVersion ?? "unknown"} is installed.");
                }
                if (!string.IsNullOrWhiteSpace(bundle.Compatibility.RequiredD2RLoaderSha256)
                    && !string.Equals(
                        await Sha256Async(loaderPath, cancellationToken),
                        bundle.Compatibility.RequiredD2RLoaderSha256,
                        StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add("D2RLoader does not match the required signed policy hash.");
                }
            }

            var corePath = Path.Combine(installDirectory, "D2RCore.dll");
            if (!string.IsNullOrWhiteSpace(bundle.Compatibility.RequiredD2RCoreSha256)
                && (!File.Exists(corePath)
                    || !string.Equals(
                        await Sha256Async(corePath, cancellationToken),
                        bundle.Compatibility.RequiredD2RCoreSha256,
                        StringComparison.OrdinalIgnoreCase)))
            {
                problems.Add("D2RCore does not match the required signed policy hash.");
            }
        }

        if (!string.IsNullOrWhiteSpace(bundle.Compatibility.RequiredModVersion))
        {
            var installedModVersion = ReadInstalledModVersion(installDirectory);
            if (!string.Equals(
                    installedModVersion,
                    bundle.Compatibility.RequiredModVersion,
                    StringComparison.OrdinalIgnoreCase))
            {
                problems.Add(
                    $"Reimagined mod {bundle.Compatibility.RequiredModVersion} is required; "
                    + $"{installedModVersion ?? "no installed mod"} was detected.");
            }
        }

        var gamePath = Path.Combine(installDirectory, "D2R.exe");
        if (!string.IsNullOrWhiteSpace(bundle.Compatibility.SupportedGameVersion)
            && bundle.Compatibility.SupportedGameVersion != "*"
            && File.Exists(gamePath))
        {
            var gameVersion = ReadGameVersion(gamePath);
            if (!string.IsNullOrWhiteSpace(gameVersion)
                && !gameVersion.StartsWith(bundle.Compatibility.SupportedGameVersion, StringComparison.OrdinalIgnoreCase))
            {
                var message = $"D2R game version {bundle.Compatibility.SupportedGameVersion} is required; {gameVersion} is installed. Update Diablo II: Resurrected in Battle.net or Steam.";
                problems.Add(message);
                blockers?.Add(new LadderBlocker(
                    LadderBlockerKind.GameVersionMismatch,
                    message,
                    bundle.Compatibility.SupportedGameVersion,
                    gameVersion));
            }
        }

        return problems;
    }

    private static string ReadGameVersion(string gamePath)
    {
        if (GameVersionReaderOverride is { } reader)
        {
            return reader(gamePath) ?? string.Empty;
        }

        var gameVersion = FileVersionInfo.GetVersionInfo(gamePath).FileVersion ?? string.Empty;
        // FileVersionInfo cannot read PE metadata on Linux; fall back to the
        // same binary reader the launcher uses for D2RLoader.exe.
        if (string.IsNullOrWhiteSpace(gameVersion) && OperatingSystem.IsLinux())
        {
            gameVersion = D2RLoaderService.ReadFileVersion(gamePath) ?? string.Empty;
        }

        return gameVersion;
    }

    private static void ValidateManifestDescriptor(LadderBundleResponse bundle, LadderBundleManifest manifest)
    {
        if (manifest.SchemaVersion is not (1 or 2)
            || manifest.SchemaVersion != bundle.SchemaVersion
            || manifest.BundleId != bundle.Id
            || manifest.LadderId != bundle.LadderId
            || manifest.Revision != bundle.Revision
            || !CompatibilityMatches(manifest.Compatibility, bundle.Compatibility)
            || manifest.Files.Count != bundle.Files.Count)
        {
            throw new InvalidDataException("The signed manifest does not match the API bundle descriptor.");
        }

        foreach (var expected in bundle.Files)
        {
            var actual = manifest.Files.SingleOrDefault(file =>
                string.Equals(file.TargetPath, expected.TargetPath, StringComparison.Ordinal));
            if (actual is null
                || !string.Equals(actual.ArchivePath, expected.ArchivePath, StringComparison.Ordinal)
                || !string.Equals(actual.FileName, expected.FileName, StringComparison.Ordinal)
                || !string.Equals(actual.Sha256, expected.Sha256, StringComparison.OrdinalIgnoreCase)
                || actual.SizeBytes != expected.SizeBytes)
            {
                throw new InvalidDataException($"The signed manifest entry for {expected.TargetPath} does not match the API descriptor.");
            }
        }

        var manifestPlugins = manifest.Plugins ?? DeriveLegacyPlugins(manifest.Files);
        if (manifestPlugins.Count != bundle.Plugins.Count)
        {
            throw new InvalidDataException("The signed manifest plugin list does not match the API descriptor.");
        }
        foreach (var expected in bundle.Plugins)
        {
            var actual = manifestPlugins.SingleOrDefault(plugin =>
                string.Equals(plugin.PluginId, expected.PluginId, StringComparison.Ordinal));
            if (actual is null
                || !string.Equals(actual.Name, expected.Name, StringComparison.Ordinal)
                || !string.Equals(actual.FileName, expected.FileName, StringComparison.Ordinal)
                || !string.Equals(actual.TargetPath, expected.TargetPath, StringComparison.Ordinal)
                || !string.Equals(actual.Sha256, expected.Sha256, StringComparison.OrdinalIgnoreCase)
                || actual.SizeBytes != expected.SizeBytes)
            {
                throw new InvalidDataException($"The signed manifest plugin entry for {expected.PluginId} does not match the API descriptor.");
            }
        }
    }

    private static bool CompatibilityMatches(
        LadderBundleCompatibility actual,
        LadderBundleCompatibility expected)
    {
        return string.Equals(actual.MinimumLauncherVersion, expected.MinimumLauncherVersion, StringComparison.Ordinal)
               && string.Equals(actual.RequiredD2RLoaderVersion, expected.RequiredD2RLoaderVersion, StringComparison.Ordinal)
               && string.Equals(actual.RequiredD2RLoaderSha256, expected.RequiredD2RLoaderSha256, StringComparison.OrdinalIgnoreCase)
               && string.Equals(actual.RequiredD2RCoreSha256, expected.RequiredD2RCoreSha256, StringComparison.OrdinalIgnoreCase)
               && string.Equals(actual.RequiredModVersion, expected.RequiredModVersion, StringComparison.Ordinal)
               && string.Equals(actual.SupportedGameVersion, expected.SupportedGameVersion, StringComparison.Ordinal);
    }

    private static string? VerifyInstalledManifest(
        InstalledLadderBundleState state,
        LadderBundleResponse bundle)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(state.ManifestBase64)
                || !string.Equals(state.ManifestSignature, bundle.ManifestSignature, StringComparison.Ordinal))
            {
                return "The installed signed manifest state is missing or was modified.";
            }

            var manifestBytes = Convert.FromBase64String(state.ManifestBase64);
            if (!string.Equals(
                    Convert.ToHexString(SHA256.HashData(manifestBytes)),
                    bundle.ManifestSha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                return "The installed signed manifest no longer matches its SHA-256.";
            }

            if (!TryLoadTrustedKey(bundle.SigningKeyId, out var publicKey, out var keyProblem))
            {
                return keyProblem;
            }

            using (publicKey)
            {
                if (!publicKey.VerifyData(
                        manifestBytes,
                        Convert.FromBase64String(state.ManifestSignature),
                        HashAlgorithmName.SHA256))
                {
                    return "The installed ladder manifest signature is invalid.";
                }
            }

            var manifest = JsonSerializer.Deserialize<LadderBundleManifest>(manifestBytes, JsonOptions)
                ?? throw new InvalidDataException("The installed ladder manifest could not be parsed.");
            ValidateManifestDescriptor(bundle, manifest);
            return null;
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException or JsonException or InvalidDataException)
        {
            return "The installed signed manifest could not be verified: " + exception.Message;
        }
    }

    private static bool TryLoadTrustedKey(string keyId, out ECDsa publicKey, out string? problem)
    {
        publicKey = ECDsa.Create();
        problem = null;
        try
        {
            var pem = TrustedKeyOverridePem;
#if DEBUG
            // Development only. A shipped launcher must never let the machine it
            // runs on choose which key it trusts - that is a one-variable bypass
            // of the whole signing chain for anyone testing their own bundles.
            if (string.IsNullOrWhiteSpace(pem))
            {
                pem = Environment.GetEnvironmentVariable("D2R_REIMAGINED_BUNDLE_PUBLIC_KEY_PEM")
                    ?.Replace("\\n", "\n", StringComparison.Ordinal);
            }
            if (string.IsNullOrWhiteSpace(pem))
            {
                var configuredPath = Environment.GetEnvironmentVariable("D2R_REIMAGINED_BUNDLE_PUBLIC_KEY_PATH");
                if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
                {
                    pem = File.ReadAllText(configuredPath);
                }
            }
#endif
            if (string.IsNullOrWhiteSpace(pem))
            {
                var safeKeyId = string.Concat(keyId.Where(character => char.IsLetterOrDigit(character) || character is '-' or '_'));
                if (!string.Equals(safeKeyId, keyId, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("The bundle signing key ID is invalid.");
                }

                var assetPath = Path.Combine(AppContext.BaseDirectory, "Assets", "LadderBundleSigningKeys", safeKeyId + ".pem");
                if (File.Exists(assetPath))
                {
                    pem = File.ReadAllText(assetPath);
                }
            }
            if (string.IsNullOrWhiteSpace(pem))
            {
                problem = $"No trusted public key is installed for ladder bundle signing key '{keyId}'.";
                publicKey.Dispose();
                publicKey = null!;
                return false;
            }

            try
            {
                publicKey.ImportFromPem(pem);
                return true;
            }
            catch (CryptographicException)
            {
                publicKey.Dispose();
                if (P256EcdsaPublicKey.TryCreate(pem, out publicKey))
                    return true;
                throw;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException or InvalidDataException)
        {
            problem = $"No trusted public key could be loaded for '{keyId}': {exception.Message}";
            publicKey?.Dispose();
            publicKey = null!;
            return false;
        }
    }

    private static async Task<InstalledLadderBundleState?> ReadStateAsync(
        string installDirectory,
        CancellationToken cancellationToken)
    {
        var path = GetStatePath(installDirectory);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            await using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return await JsonSerializer.DeserializeAsync<InstalledLadderBundleState>(stream, JsonOptions, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            LaunchDiagnostics.Log($"Could not read ladder bundle state: {exception.Message}");
            return null;
        }
    }

    private static async Task WriteStateAsync(
        string installDirectory,
        InstalledLadderBundleState state,
        CancellationToken cancellationToken)
    {
        var path = GetStatePath(installDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".partial";
        await using (var stream = File.Create(temporary))
        {
            await JsonSerializer.SerializeAsync(stream, state, JsonOptions, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }

        File.Move(temporary, path, overwrite: true);
    }

    private static string GetStatePath(string installDirectory)
        => Path.Combine(installDirectory, ".reimagined-launcher", "ladder-bundles", StateFileName);

    private static void DeleteState(string installDirectory)
    {
        foreach (var path in new[] { GetStatePath(installDirectory) })
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private static async Task StageVerifiedFilesAsync(
        string stagingRoot,
        string archivePath,
        LadderBundleManifest manifest,
        CancellationToken cancellationToken)
    {
        await using var bundleStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var archive = new ZipArchive(bundleStream, ZipArchiveMode.Read);
        foreach (var file in manifest.Files)
        {
            var staged = ResolveUnderRoot(stagingRoot, file.TargetPath);
            Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
            var entry = archive.GetEntry(file.ArchivePath)
                ?? throw new InvalidDataException($"The verified ladder bundle is missing {file.ArchivePath}.");
            await using var input = entry.Open();
            await using var output = new FileStream(
                staged,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await input.CopyToAsync(output, cancellationToken);
            await output.FlushAsync(cancellationToken);
            if (output.Length != file.SizeBytes)
            {
                throw new InvalidDataException($"{file.TargetPath} changed while the verified package was being staged.");
            }
        }
    }

    private static string ResolveTargetPath(string installDirectory, string targetPath)
    {
        ValidateRelativePath(targetPath);
        var normalized = ModInstallationPaths.ToLadderPath(targetPath).Replace('/', Path.DirectorySeparatorChar);
        var path = Path.GetFullPath(Path.Combine(installDirectory, normalized));
        var root = Path.GetFullPath(installDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("A ladder bundle target escapes the D2R installation.");
        }

        var allowedRoot = Path.GetFullPath(ModInstallationPaths.LadderModRoot(installDirectory))
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(allowedRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Ladder bundle files may only target the Reimagined mod directory.");
        }

        return path;
    }

    private static IEnumerable<string> EnumerateInstalledModFiles(string installDirectory)
    {
        var root = ModInstallationPaths.LadderModRoot(installDirectory);
        return Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            : [];
    }

    private static async Task<bool> RuntimeBaselineMatchesAsync(
        string installDirectory,
        LadderBundleManifestFile file,
        CancellationToken cancellationToken)
    {
        if (!LadderRuntimeFileService.IsMutableSignedPath(file.TargetPath))
        {
            return false;
        }

        var targetPath = ResolveTargetPath(installDirectory, file.TargetPath);
        var baselinePath = LadderRuntimeFileService.GetBaselinePath(installDirectory, targetPath);
        if (!File.Exists(baselinePath))
        {
            return false;
        }

        var info = new FileInfo(baselinePath);
        return info.Length == file.SizeBytes
               && string.Equals(
                   await Sha256Async(baselinePath, cancellationToken),
                   file.Sha256,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveUnderRoot(string root, string relativePath)
    {
        ValidateRelativePath(relativePath);
        var path = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("A ladder bundle path escapes its transaction directory.");
        }

        return path;
    }

    private static void ValidateRelativePath(string path)
    {
        var normalized = path.Replace('\\', '/');
        var segments = normalized.Split('/');
        if (string.IsNullOrWhiteSpace(path)
            || path.StartsWith('/')
            || path.StartsWith('\\')
            || path.Contains("../", StringComparison.Ordinal)
            || path.Contains("..\\", StringComparison.Ordinal)
            || path.Contains(':', StringComparison.Ordinal)
            || path.Contains("//", StringComparison.Ordinal)
            || segments.Any(segment => segment is "" or "." or "..")
            || Path.IsPathRooted(path))
        {
            throw new InvalidDataException("The ladder bundle contains an unsafe path.");
        }
    }

    private static void ValidateManagedFile(LadderBundleManifestFile file)
    {
        ValidateRelativePath(file.ArchivePath);
        ValidateRelativePath(file.TargetPath);
        if (!file.TargetPath.StartsWith("mods/Reimagined/", StringComparison.Ordinal)
            || !string.Equals(file.ArchivePath, "payload/" + file.TargetPath, StringComparison.Ordinal)
            || !string.Equals(file.FileName, Path.GetFileName(file.TargetPath), StringComparison.Ordinal)
            || file.Sha256.Length != 64
            || file.Sha256.Any(character => !Uri.IsHexDigit(character)))
        {
            throw new InvalidDataException("The ladder bundle contains an invalid managed file descriptor.");
        }
    }

    private static IReadOnlyList<LadderBundlePlugin> DeriveLegacyPlugins(
        IReadOnlyList<LadderBundleManifestFile> files)
    {
        return files
            .Where(file => file.Kind == D2RLoaderExtensionKind.Plugin && !string.IsNullOrWhiteSpace(file.PluginId))
            .Select(file => new LadderBundlePlugin(
                file.PluginId,
                string.IsNullOrWhiteSpace(file.Name) ? file.PluginId : file.Name,
                file.FileName,
                file.TargetPath,
                file.SizeBytes,
                file.Sha256))
            .ToArray();
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry, long limit)
    {
        using var input = entry.Open();
        using var output = new MemoryStream((int)Math.Min(entry.Length, int.MaxValue));
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            var read = input.Read(buffer, 0, buffer.Length);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > limit)
            {
                throw new InvalidDataException("A ladder bundle entry exceeds its allowed size.");
            }
            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private static string HashEntry(ZipArchiveEntry entry, long limit)
    {
        using var input = entry.Open();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            var read = input.Read(buffer, 0, buffer.Length);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > limit)
            {
                throw new InvalidDataException("A ladder bundle entry exceeds its allowed size.");
            }
            hash.AppendData(buffer, 0, read);
        }

        if (total != entry.Length)
        {
            throw new InvalidDataException("A ladder bundle entry has inconsistent size metadata.");
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static async Task<string> Sha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    /// <summary>
    /// D2RLoader stamps a full semantic version onto its binaries
    /// ("1.2.0-beta+preview.3"), which <see cref="Version"/> cannot parse at
    /// all. Compatibility here is about the numeric release, so only that part
    /// takes part in the comparison - a prerelease of the required version
    /// counts as that version. Pin the exact build with the SHA-256 policy
    /// fields when a prerelease must not qualify.
    /// </summary>
    internal static bool TryParseVersionCore(string? value, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var core = value.Split('+', 2)[0].Split('-', 2)[0].Trim();
        return Version.TryParse(core, out version!);
    }

    /// <summary>
    /// A packed install keeps modinfo.json inside Reimagined.mpq; an unpacked
    /// one keeps it beside the folder. Both are real layouts in the wild, so
    /// looking in only one place reports a correct install as the wrong version.
    /// </summary>
    private static string? ReadInstalledModVersion(string installDirectory)
    {
        var ladderRoot = ModInstallationPaths.LadderModRoot(installDirectory);
        var ladderVersion = ReadJsonString(Path.Combine(ladderRoot, "modinfo.json"), "version")
               ?? ReadJsonString(Path.Combine(ladderRoot, ModInstallationPaths.LadderModName + ".mpq", "modinfo.json"), "version");
        if (!string.IsNullOrWhiteSpace(ladderVersion))
        {
            return ladderVersion;
        }

        // Fall back to the normal mod location before the ladder bundle has
        // been downloaded and installed.
        var normalRoot = Path.Combine(installDirectory, "mods", ModInstallationPaths.NormalModName);
        return ReadJsonString(Path.Combine(normalRoot, "modinfo.json"), "version")
               ?? ReadJsonString(Path.Combine(normalRoot, ModInstallationPaths.NormalModName + ".mpq", "modinfo.json"), "version");
    }

    private static string? ReadJsonString(string path, string propertyName)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.TryGetProperty(propertyName, out var value) ? value.GetString() : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}
