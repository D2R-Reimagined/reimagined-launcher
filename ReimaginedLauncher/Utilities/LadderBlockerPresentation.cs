using System;
using System.Collections.Generic;
using System.Linq;

namespace ReimaginedLauncher.Utilities;

public enum LadderBlockerActionKind
{
    None,
    CheckLauncherUpdate
}

public sealed record LadderBlockerNotice(
    string ButtonTitle,
    string ButtonSubtitle,
    string BannerTitle,
    string BannerMessage,
    string? BannerHint,
    string PolicySummary,
    string NotificationTitle,
    string NotificationMessage,
    LadderBlockerActionKind ActionKind = LadderBlockerActionKind.None,
    string? ActionLabel = null);

public static class LadderBlockerPresentation
{
    public static string FormatStoreName(InstallationType installType) => installType switch
    {
        InstallationType.BattleNet => "Battle.net",
        InstallationType.Steam => "Steam",
        InstallationType.Lutris => "Battle.net in Lutris",
        _ => "Battle.net or Steam"
    };

    public static string FormatBlockerForProfile(LadderBlocker blocker, InstallationType installType)
    {
        return blocker.Kind switch
        {
            LadderBlockerKind.GameVersionMismatch
                when !string.IsNullOrWhiteSpace(blocker.RequiredVersion)
                     && !string.IsNullOrWhiteSpace(blocker.InstalledVersion) =>
                $"D2R game version {blocker.RequiredVersion} is required, but {blocker.InstalledVersion} is installed. "
                + $"Update Diablo II: Resurrected in {FormatStoreName(installType)}, then click Re-check.",
            LadderBlockerKind.LauncherUpdateRequired
                when !string.IsNullOrWhiteSpace(blocker.RequiredVersion)
                     && !string.IsNullOrWhiteSpace(blocker.InstalledVersion) =>
                $"Launcher {blocker.RequiredVersion} or newer is required, but {blocker.InstalledVersion} is installed. "
                + "Update the D2R Reimagined Launcher to play this ladder.",
            _ => blocker.Message
        };
    }

    public static LadderBlockerNotice? Resolve(
        LadderBundleReadiness? readiness,
        IReadOnlyList<string> missingRequiredExtensions,
        bool loaderAvailable,
        string? loaderUnavailableReason,
        bool isActionBlocked,
        InstallationType installType)
    {
        if (readiness is { CanRepair: false })
        {
            var blockers = readiness.ActiveBlockers.Count > 0
                ? readiness.ActiveBlockers
                : [new LadderBlocker(LadderBlockerKind.Other, readiness.Status)];
            return FromBlockers(blockers, installType);
        }

        if (isActionBlocked && missingRequiredExtensions.Count > 0)
        {
            var count = missingRequiredExtensions.Count;
            var detail = $"Required ladder extension(s) are missing or do not match the approved hash: {string.Join(", ", missingRequiredExtensions)}.";
            return new LadderBlockerNotice(
                ButtonTitle: "Extensions Required",
                ButtonSubtitle: $"{count} required {(count == 1 ? "extension" : "extensions")} missing",
                BannerTitle: "Required ladder extensions are missing",
                BannerMessage: detail,
                BannerHint: "Install or update the required extensions below, then click Re-check.",
                PolicySummary: "Blocked: Required extensions need attention",
                NotificationTitle: "Required extensions missing",
                NotificationMessage: detail);
        }

        if (!loaderAvailable)
        {
            var reason = string.IsNullOrWhiteSpace(loaderUnavailableReason)
                ? "The required loader is unavailable for this installation."
                : loaderUnavailableReason;
            var isFlatpak = reason.Contains("Flatpak", StringComparison.OrdinalIgnoreCase);
            var isMissing = reason.Contains("not found", StringComparison.OrdinalIgnoreCase)
                            || reason.Contains("not installed", StringComparison.OrdinalIgnoreCase);
            return new LadderBlockerNotice(
                ButtonTitle: isFlatpak ? "Loader Unavailable" : "Loader Required",
                ButtonSubtitle: isFlatpak
                    ? "Flatpak Steam unsupported"
                    : isMissing
                        ? "Install loader beside D2R.exe"
                        : "See loader requirement below",
                BannerTitle: "Loader setup required for Ladder",
                BannerMessage: reason,
                BannerHint: "Resolve the loader requirement above, then click Re-check.",
                PolicySummary: "Blocked: Loader unavailable",
                NotificationTitle: "Loader unavailable",
                NotificationMessage: reason);
        }

        if (isActionBlocked && readiness is null)
        {
            const string message = "Could not verify the signed ladder package or extensions.";
            return new LadderBlockerNotice(
                ButtonTitle: "Ladder Blocked",
                ButtonSubtitle: "Verification failed · Click Re-check",
                BannerTitle: "Could not verify ladder requirements",
                BannerMessage: message,
                BannerHint: "Check your connection and click Re-check to try again.",
                PolicySummary: "Blocked: Could not verify ladder requirements",
                NotificationTitle: "Ladder verification failed",
                NotificationMessage: message + " Click Re-check to try again.");
        }

        return null;
    }

    private static LadderBlockerNotice FromBlockers(IReadOnlyList<LadderBlocker> blockers, InstallationType installType)
    {
        var ordered = blockers
            .OrderBy(blocker => Priority(blocker.Kind))
            .ToArray();
        var primary = ordered[0];
        var notice = DescribePrimary(primary, installType);
        var needsLauncherUpdate = ordered.Any(blocker =>
            blocker.Kind is LadderBlockerKind.LauncherUpdateRequired or LadderBlockerKind.UntrustedSigningKey);

        if (ordered.Length == 1)
        {
            return notice;
        }

        var extraCount = ordered.Length - 1;
        return notice with
        {
            ButtonSubtitle = $"{notice.ButtonSubtitle} (+{extraCount} more)",
            BannerMessage = string.Join(
                Environment.NewLine,
                ordered.Select(blocker => $"• {FormatBlockerForProfile(blocker, installType)}")),
            NotificationMessage = string.Join(
                " ",
                ordered.Select(blocker => FormatBlockerForProfile(blocker, installType))),
            ActionKind = needsLauncherUpdate ? LadderBlockerActionKind.CheckLauncherUpdate : notice.ActionKind,
            ActionLabel = needsLauncherUpdate ? "Check for Update" : notice.ActionLabel
        };
    }

    private static LadderBlockerNotice DescribePrimary(LadderBlocker blocker, InstallationType installType)
    {
        var store = FormatStoreName(installType);
        return blocker.Kind switch
        {
            LadderBlockerKind.GameVersionMismatch
                when !string.IsNullOrWhiteSpace(blocker.RequiredVersion)
                     && !string.IsNullOrWhiteSpace(blocker.InstalledVersion) =>
                new LadderBlockerNotice(
                    ButtonTitle: $"Update D2R to {blocker.RequiredVersion}",
                    ButtonSubtitle: $"{blocker.InstalledVersion} installed · Update in {store}",
                    BannerTitle: $"Update Diablo II: Resurrected to {blocker.RequiredVersion} to play Ladder",
                    BannerMessage: $"D2R game version {blocker.RequiredVersion} is required, but {blocker.InstalledVersion} is installed.",
                    BannerHint: $"Update Diablo II: Resurrected in {store}, then click Re-check. If you already updated D2R, verify your Install Directory points to the updated folder.",
                    PolicySummary: $"Blocked: D2R {blocker.RequiredVersion} required ({blocker.InstalledVersion} installed)",
                    NotificationTitle: "D2R update required",
                    NotificationMessage: FormatBlockerForProfile(blocker, installType)),

            LadderBlockerKind.LauncherUpdateRequired
                when !string.IsNullOrWhiteSpace(blocker.RequiredVersion)
                     && !string.IsNullOrWhiteSpace(blocker.InstalledVersion) =>
                new LadderBlockerNotice(
                    ButtonTitle: "Update Launcher",
                    ButtonSubtitle: $"v{blocker.RequiredVersion}+ required (v{blocker.InstalledVersion} installed)",
                    BannerTitle: $"Update the launcher to {blocker.RequiredVersion} or newer to play Ladder",
                    BannerMessage: $"Launcher {blocker.RequiredVersion} or newer is required, but {blocker.InstalledVersion} is installed.",
                    BannerHint: "Click Check for Update to install the latest D2R Reimagined Launcher.",
                    PolicySummary: $"Blocked: Launcher {blocker.RequiredVersion}+ required ({blocker.InstalledVersion} installed)",
                    NotificationTitle: "Launcher update required",
                    NotificationMessage: FormatBlockerForProfile(blocker, installType),
                    ActionKind: LadderBlockerActionKind.CheckLauncherUpdate,
                    ActionLabel: "Check for Update"),

            LadderBlockerKind.UntrustedSigningKey =>
                new LadderBlockerNotice(
                    ButtonTitle: "Update Launcher",
                    ButtonSubtitle: "Missing ladder signing key",
                    BannerTitle: "Launcher update required for this ladder",
                    BannerMessage: blocker.Message,
                    BannerHint: "Click Check for Update so this launcher trusts this ladder's signing key, then click Re-check.",
                    PolicySummary: "Blocked: Launcher cannot verify this ladder's signing key",
                    NotificationTitle: "Launcher update required",
                    NotificationMessage: $"{blocker.Message} Update the D2R Reimagined Launcher and try again.",
                    ActionKind: LadderBlockerActionKind.CheckLauncherUpdate,
                    ActionLabel: "Check for Update"),

            LadderBlockerKind.NoTrustedLoader =>
                new LadderBlockerNotice(
                    ButtonTitle: "Ladder Unavailable",
                    ButtonSubtitle: "No trusted loader published",
                    BannerTitle: "Ladder loader build is not published yet",
                    BannerMessage: blocker.Message,
                    BannerHint: "Wait for a ladder administrator to publish a trusted loader build, then click Re-check.",
                    PolicySummary: "Blocked: No trusted loader build published",
                    NotificationTitle: "Ladder unavailable",
                    NotificationMessage: blocker.Message),

            LadderBlockerKind.LegacyBundle =>
                new LadderBlockerNotice(
                    ButtonTitle: "Ladder Unavailable",
                    ButtonSubtitle: "Package needs admin update",
                    BannerTitle: "Ladder package unavailable",
                    BannerMessage: blocker.Message,
                    BannerHint: "Ask a ladder administrator to publish a schema 2 signed package.",
                    PolicySummary: "Blocked: Ladder needs a newer signed package",
                    NotificationTitle: "Ladder unavailable",
                    NotificationMessage: blocker.Message),

            LadderBlockerKind.NoActiveBundle =>
                new LadderBlockerNotice(
                    ButtonTitle: "Ladder Unavailable",
                    ButtonSubtitle: "No active ladder package",
                    BannerTitle: "Ladder package unavailable",
                    BannerMessage: blocker.Message,
                    BannerHint: "Wait for a signed package to be published for this ladder, then click Re-check.",
                    PolicySummary: "Blocked: No signed ladder package active",
                    NotificationTitle: "Ladder unavailable",
                    NotificationMessage: blocker.Message),

            _ => new LadderBlockerNotice(
                ButtonTitle: "Ladder Blocked",
                ButtonSubtitle: "See requirements below",
                BannerTitle: "Ladder launch is blocked",
                BannerMessage: blocker.Message,
                BannerHint: "Resolve the issue above, then click Re-check.",
                PolicySummary: "Blocked: Resolve the requirements below",
                NotificationTitle: "Ladder blocked",
                NotificationMessage: blocker.Message)
        };
    }

    private static int Priority(LadderBlockerKind kind) => kind switch
    {
        LadderBlockerKind.GameVersionMismatch => 0,
        LadderBlockerKind.LauncherUpdateRequired => 1,
        LadderBlockerKind.UntrustedSigningKey => 2,
        LadderBlockerKind.NoTrustedLoader => 3,
        LadderBlockerKind.LegacyBundle => 4,
        LadderBlockerKind.NoActiveBundle => 5,
        LadderBlockerKind.InvalidInstallDirectory => 6,
        _ => 7
    };
}
