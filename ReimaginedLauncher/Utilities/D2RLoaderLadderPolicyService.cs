using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace ReimaginedLauncher.Utilities;

public sealed record LadderExtensionApproval(
    Guid Id,
    string Name,
    string FileName,
    string Sha256,
    D2RLoaderExtensionKind Kind,
    bool IsRequired = false);

public sealed record LadderApprovedExtensionState(
    LadderExtensionApproval Approval,
    bool IsInstalled,
    bool IsLadderDisabled,
    string? Version = null,
    string? Author = null);

public sealed record LadderD2RLoaderPolicyPreview(
    IReadOnlyList<LadderApprovedExtensionState> ApprovedExtensions,
    IReadOnlyList<D2RLoaderExtensionInfo> UnapprovedExtensions);

public sealed record LadderD2RLoaderPolicyResult(
    IReadOnlyList<D2RLoaderExtensionInfo> UnapprovedMoved,
    IReadOnlyList<D2RLoaderExtensionInfo> UnselectedMoved,
    int RestoredCount);

public static partial class D2RLoaderService
{
    private const string LadderDisabledFolderName = "ladder-disabled";

    public static async Task<LadderD2RLoaderPolicyPreview> PreviewLadderPolicyAsync(
        string? installDirectory,
        IReadOnlyList<LadderExtensionApproval> approvals,
        CancellationToken cancellationToken = default)
    {
        var inventory = DiscoverForLadderPolicy(installDirectory);
        var onlineInventory = Discover(installDirectory, LaunchExperience.Online, includeManualDisabled: true);
        var matches = await MatchApprovalsAsync(inventory.Extensions, approvals, cancellationToken);
        var approvedStates = approvals
            .Select(approval =>
            {
                var installed = matches.FirstOrDefault(match => match.Approval.Id == approval.Id)?.Extension;
                var fallback = installed
                    ?? inventory.Extensions.FirstOrDefault(extension =>
                        extension.Kind == approval.Kind
                        && string.Equals(extension.FileName, approval.FileName, StringComparison.OrdinalIgnoreCase))
                    ?? onlineInventory.Extensions.FirstOrDefault(extension =>
                        extension.Kind == approval.Kind
                        && string.Equals(extension.FileName, approval.FileName, StringComparison.OrdinalIgnoreCase));
                return new LadderApprovedExtensionState(
                    approval,
                    installed is not null,
                    installed?.IsLadderDisabled ?? false,
                    installed?.Version,
                    installed?.Author ?? fallback?.Author);
            })
            .OrderBy(state => state.Approval.Kind)
            .ThenBy(state => state.Approval.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var approvedPaths = matches
            .Select(match => match.Extension.FilePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unapproved = inventory.Extensions
            .Where(extension => !approvedPaths.Contains(extension.FilePath))
            .ToArray();

        return new LadderD2RLoaderPolicyPreview(approvedStates, unapproved);
    }

    public static async Task<LadderD2RLoaderPolicyResult> ApplyLadderPolicyAsync(
        string? installDirectory,
        IReadOnlyList<LadderExtensionApproval> approvals,
        IReadOnlySet<Guid> selectedApprovalIds,
        CancellationToken cancellationToken = default)
    {
        var initialInventory = Discover(installDirectory, LaunchExperience.Ladder);
        var restoredCount = RestoreDisabledRoots(initialInventory.ModRoot);
        var inventory = Discover(installDirectory, LaunchExperience.Ladder);
        var matches = await MatchApprovalsAsync(inventory.Extensions, approvals, cancellationToken);
        var approvalByPath = matches.ToDictionary(
            match => match.Extension.FilePath,
            match => match.Approval,
            StringComparer.OrdinalIgnoreCase);
        var matchedApprovalIds = matches
            .Select(match => match.Approval.Id)
            .ToHashSet();
        var missingRequired = approvals
            .Where(approval => approval.IsRequired && !matchedApprovalIds.Contains(approval.Id))
            .Select(approval => approval.Name)
            .ToArray();
        if (missingRequired.Length > 0)
        {
            throw new InvalidOperationException(
                $"Required ladder extension(s) are not installed or do not match the approved hash: {string.Join(", ", missingRequired)}.");
        }

        var unapprovedMoved = new List<D2RLoaderExtensionInfo>();
        var unselectedMoved = new List<D2RLoaderExtensionInfo>();

        foreach (var extension in inventory.Extensions)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!approvalByPath.TryGetValue(extension.FilePath, out var approval))
            {
                MoveToLadderDisabledFolder(inventory, extension);
                unapprovedMoved.Add(extension);
            }
            else if (!approval.IsRequired && !selectedApprovalIds.Contains(approval.Id))
            {
                MoveToLadderDisabledFolder(inventory, extension);
                unselectedMoved.Add(extension);
            }
        }

        return new LadderD2RLoaderPolicyResult(unapprovedMoved, unselectedMoved, restoredCount);
    }

    /// <summary>
    /// Parks all active global D2RLoader plugins and patches in
    /// <c>d2rloader/ladder-disabled</c> when entering Ladder mode so Ladder never
    /// launches with global extensions.
    /// </summary>
    public static int DisableGlobalExtensionsForLadder(string? installDirectory)
    {
        var inventory = Discover(installDirectory, LaunchExperience.Ladder);
        var moved = 0;
        foreach (var extension in inventory.Extensions.Where(item => item.Scope == D2RLoaderExtensionScope.Global))
        {
            MoveToLadderDisabledFolder(inventory, extension);
            moved++;
        }

        return moved;
    }

    public static int RestoreLadderDisabledExtensions(string? installDirectory, LaunchExperience experience = LaunchExperience.Online)
    {
        var inventory = Discover(installDirectory, experience);
        return RestoreDisabledRoots(inventory.GlobalRoot)
               + RestoreDisabledRoots(inventory.ModRoot);
    }

    private static D2RLoaderInventory DiscoverForLadderPolicy(string? installDirectory)
    {
        var inventory = Discover(installDirectory, LaunchExperience.Ladder);
        var extensions = inventory.Extensions.ToList();
        foreach (var globalRoot in GetLoaderRoots(inventory.GlobalRoot))
        {
            AddExtensions(
                extensions,
                Path.Combine(globalRoot, LadderDisabledFolderName),
                D2RLoaderExtensionScope.Global,
                isLadderDisabled: true);
        }

        foreach (var modRoot in GetLoaderRoots(inventory.ModRoot))
        {
            AddExtensions(
                extensions,
                Path.Combine(modRoot, LadderDisabledFolderName),
                D2RLoaderExtensionScope.Reimagined,
                isLadderDisabled: true);
        }

        return new D2RLoaderInventory
        {
            InstallDirectory = inventory.InstallDirectory,
            LoaderPath = inventory.LoaderPath,
            GlobalRoot = inventory.GlobalRoot,
            ModRoot = inventory.ModRoot,
            IsInstalled = inventory.IsInstalled,
            Version = inventory.Version,
            AllowGlobalExtensions = inventory.AllowGlobalExtensions,
            AllowModExtensions = inventory.AllowModExtensions,
            Extensions = extensions
        };
    }

    internal static IReadOnlyList<D2RLoaderExtensionInfo> DiscoverLadderModExtensions(string ladderModRoot)
    {
        var extensions = new List<D2RLoaderExtensionInfo>();
        foreach (var loaderFolder in new[] { LoaderFolderName, ReimaginedLoaderFolderName })
        {
            var loaderRoot = Path.Combine(ladderModRoot, loaderFolder);
            AddExtensions(extensions, loaderRoot, D2RLoaderExtensionScope.Reimagined, isLadderDisabled: false);
            AddExtensions(
                extensions,
                Path.Combine(loaderRoot, LadderDisabledFolderName),
                D2RLoaderExtensionScope.Reimagined,
                isLadderDisabled: true);
        }

        return extensions
            .GroupBy(extension => (
                extension.Kind,
                LoaderFolder: IsPathUnderRoot(extension.FilePath, Path.Combine(ladderModRoot, ReimaginedLoaderFolderName))
                    ? ReimaginedLoaderFolderName
                    : LoaderFolderName,
                Name: extension.FileName.ToUpperInvariant()))
            .Select(group => group.FirstOrDefault(item => !item.IsLadderDisabled) ?? group.First())
            .OrderBy(extension => extension.Kind)
            .ThenBy(extension => extension.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(extension => extension.FileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static async Task<IReadOnlyList<ApprovalMatch>> MatchApprovalsAsync(
        IReadOnlyList<D2RLoaderExtensionInfo> extensions,
        IReadOnlyList<LadderExtensionApproval> approvals,
        CancellationToken cancellationToken)
    {
        var matches = new List<ApprovalMatch>();
        foreach (var extension in extensions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (extension.Scope != D2RLoaderExtensionScope.Reimagined)
            {
                continue;
            }

            var candidates = approvals.Where(approval =>
                approval.Kind == extension.Kind
                && string.Equals(approval.FileName, extension.FileName, StringComparison.OrdinalIgnoreCase));
            if (!candidates.Any())
            {
                continue;
            }

            var sha256 = await ComputeSha256Async(extension.FilePath, cancellationToken);
            var approval = candidates.FirstOrDefault(candidate =>
                string.Equals(candidate.Sha256.Trim(), sha256, StringComparison.OrdinalIgnoreCase));
            if (approval is not null)
            {
                matches.Add(new ApprovalMatch(approval, extension));
            }
        }

        return matches;
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash);
    }

    private static void MoveToLadderDisabledFolder(
        D2RLoaderInventory inventory,
        D2RLoaderExtensionInfo extension)
    {
        var root = ResolveExtensionLoaderRoot(inventory, extension);
        var kindFolder = extension.Kind == D2RLoaderExtensionKind.Plugin ? "plugins" : "patches";
        var disabledDirectory = Path.Combine(root, LadderDisabledFolderName, kindFolder);
        var destination = Path.Combine(disabledDirectory, extension.FileName);

        Directory.CreateDirectory(disabledDirectory);
        // The active copy is authoritative. A held copy can be left behind by an
        // interrupted policy change or by moving the extension between scopes.
        File.Move(extension.FilePath, destination, overwrite: true);
    }

    private static string ResolveExtensionLoaderRoot(
        D2RLoaderInventory inventory,
        D2RLoaderExtensionInfo extension)
    {
        var primaryRoot = extension.Scope == D2RLoaderExtensionScope.Global
            ? inventory.GlobalRoot
            : inventory.ModRoot;
        var rlRoot = GetSiblingReimaginedLoaderRoot(primaryRoot);
        var rlPrefix = Path.GetFullPath(rlRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.IsNullOrWhiteSpace(extension.FilePath)
            && Path.GetFullPath(extension.FilePath).StartsWith(rlPrefix, comparison))
        {
            return rlRoot;
        }

        return primaryRoot;
    }

    private static int RestoreDisabledRoots(string primaryLoaderRoot)
    {
        var restored = 0;
        foreach (var root in GetLoaderRoots(primaryLoaderRoot))
        {
            restored += RestoreDisabledRoot(root);
        }

        return restored;
    }

    private static IEnumerable<string> GetLoaderRoots(string primaryLoaderRoot)
    {
        yield return primaryLoaderRoot;
        yield return GetSiblingReimaginedLoaderRoot(primaryLoaderRoot);
    }

    private static string GetSiblingReimaginedLoaderRoot(string primaryLoaderRoot)
    {
        var parent = Path.GetDirectoryName(primaryLoaderRoot);
        return string.IsNullOrEmpty(parent)
            ? ReimaginedLoaderFolderName
            : Path.Combine(parent, ReimaginedLoaderFolderName);
    }

    private static int RestoreDisabledRoot(string root)
    {
        var disabledRoot = Path.Combine(root, LadderDisabledFolderName);
        return RestoreDisabledKind(disabledRoot, root, "plugins", "*.dll")
               + RestoreDisabledKind(disabledRoot, root, "patches", "*.json");
    }

    private static int RestoreDisabledKind(
        string disabledRoot,
        string activeRoot,
        string kindFolder,
        string pattern)
    {
        var sourceDirectory = Path.Combine(disabledRoot, kindFolder);
        if (!Directory.Exists(sourceDirectory))
        {
            return 0;
        }

        var destinationDirectory = Path.Combine(activeRoot, kindFolder);
        var restoredCount = 0;
        foreach (var source in Directory.GetFiles(sourceDirectory, pattern, SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(source);
            var destination = Path.Combine(destinationDirectory, fileName);
            if (File.Exists(destination))
            {
                continue;
            }

            Directory.CreateDirectory(destinationDirectory);
            File.Move(source, destination);
            restoredCount++;
        }

        return restoredCount;
    }

    private sealed record ApprovalMatch(
        LadderExtensionApproval Approval,
        D2RLoaderExtensionInfo Extension);
}
