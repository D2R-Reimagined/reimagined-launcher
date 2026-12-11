using ReimaginedLauncher.Utilities;
using Xunit;

namespace ReimaginedLauncher.Tests;

public sealed class LadderBlockerPresentationTests
{
    [Theory]
    [InlineData(InstallationType.BattleNet, "Battle.net")]
    [InlineData(InstallationType.Steam, "Steam")]
    [InlineData(InstallationType.Lutris, "Battle.net in Lutris")]
    public void GameVersionMismatchRelaysRequiredAndInstalledVersionForStore(
        InstallationType installType,
        string expectedStore)
    {
        var blocker = new LadderBlocker(
            LadderBlockerKind.GameVersionMismatch,
            "D2R game version 3.4 is required; 3.3.93847 is installed. Update Diablo II: Resurrected in Battle.net or Steam.",
            RequiredVersion: "3.4",
            InstalledVersion: "3.3.93847");
        var readiness = new LadderBundleReadiness(
            IsReady: false,
            CanRepair: false,
            Status: blocker.Message,
            Problems: [blocker.Message, "Ladder bundle is not downloaded."],
            IsInstalled: false,
            Blockers: [blocker]);

        var notice = LadderBlockerPresentation.Resolve(
            readiness,
            missingRequiredExtensions: [],
            loaderAvailable: true,
            loaderUnavailableReason: null,
            isActionBlocked: true,
            installType: installType);

        Assert.NotNull(notice);
        Assert.Equal("Update D2R to 3.4", notice.ButtonTitle);
        Assert.Equal($"3.3.93847 installed · Update in {expectedStore}", notice.ButtonSubtitle);
        Assert.Contains("3.4", notice.BannerTitle);
        Assert.Contains("3.3.93847", notice.BannerMessage);
        Assert.Contains(expectedStore, notice.BannerHint);
        Assert.Equal("Blocked: D2R 3.4 required (3.3.93847 installed)", notice.PolicySummary);
        Assert.Equal("D2R update required", notice.NotificationTitle);
        Assert.Contains(expectedStore, notice.NotificationMessage);
        Assert.Equal(LadderBlockerActionKind.None, notice.ActionKind);
    }

    [Fact]
    public void GameVersionMismatchTakesPriorityOverMissingLoader()
    {
        var blocker = new LadderBlocker(
            LadderBlockerKind.GameVersionMismatch,
            "D2R game version 3.4 is required; 3.3.93847 is installed.",
            RequiredVersion: "3.4",
            InstalledVersion: "3.3.93847");
        var readiness = new LadderBundleReadiness(
            IsReady: false,
            CanRepair: false,
            Status: blocker.Message,
            Problems: [blocker.Message],
            Blockers: [blocker]);

        var notice = LadderBlockerPresentation.Resolve(
            readiness,
            missingRequiredExtensions: [],
            loaderAvailable: false,
            loaderUnavailableReason: "D2RLoader.exe was not found beside D2R.exe.",
            isActionBlocked: true,
            installType: InstallationType.BattleNet);

        Assert.NotNull(notice);
        Assert.Equal("Update D2R to 3.4", notice.ButtonTitle);
    }

    [Fact]
    public void LauncherUpdateRequiredOffersCheckForUpdateAction()
    {
        var blocker = new LadderBlocker(
            LadderBlockerKind.LauncherUpdateRequired,
            "Launcher 0.21.0 or newer is required; 0.20.2 is installed.",
            RequiredVersion: "0.21.0",
            InstalledVersion: "0.20.2");
        var readiness = new LadderBundleReadiness(
            IsReady: false,
            CanRepair: false,
            Status: blocker.Message,
            Problems: [blocker.Message],
            Blockers: [blocker]);

        var notice = LadderBlockerPresentation.Resolve(
            readiness,
            missingRequiredExtensions: [],
            loaderAvailable: true,
            loaderUnavailableReason: null,
            isActionBlocked: true,
            installType: InstallationType.BattleNet);

        Assert.NotNull(notice);
        Assert.Equal("Update Launcher", notice.ButtonTitle);
        Assert.Equal("v0.21.0+ required (v0.20.2 installed)", notice.ButtonSubtitle);
        Assert.Equal(LadderBlockerActionKind.CheckLauncherUpdate, notice.ActionKind);
        Assert.Equal("Check for Update", notice.ActionLabel);
    }

    [Fact]
    public void MultipleBlockersCombineMessagesAndPreserveLauncherUpdateAction()
    {
        var gameBlocker = new LadderBlocker(
            LadderBlockerKind.GameVersionMismatch,
            "D2R game version 3.4 is required; 3.3.93847 is installed.",
            RequiredVersion: "3.4",
            InstalledVersion: "3.3.93847");
        var launcherBlocker = new LadderBlocker(
            LadderBlockerKind.LauncherUpdateRequired,
            "Launcher 0.21.0 or newer is required; 0.20.2 is installed.",
            RequiredVersion: "0.21.0",
            InstalledVersion: "0.20.2");
        var readiness = new LadderBundleReadiness(
            IsReady: false,
            CanRepair: false,
            Status: gameBlocker.Message + " " + launcherBlocker.Message,
            Problems: [launcherBlocker.Message, gameBlocker.Message],
            Blockers: [launcherBlocker, gameBlocker]);

        var notice = LadderBlockerPresentation.Resolve(
            readiness,
            missingRequiredExtensions: [],
            loaderAvailable: true,
            loaderUnavailableReason: null,
            isActionBlocked: true,
            installType: InstallationType.Steam);

        Assert.NotNull(notice);
        Assert.Equal("Update D2R to 3.4", notice.ButtonTitle);
        Assert.Contains("(+1 more)", notice.ButtonSubtitle);
        Assert.Contains("3.3.93847", notice.BannerMessage);
        Assert.Contains("0.21.0", notice.BannerMessage);
        Assert.Equal(LadderBlockerActionKind.CheckLauncherUpdate, notice.ActionKind);
        Assert.Equal("Check for Update", notice.ActionLabel);
    }

    [Fact]
    public void RepairableReadinessDoesNotShowBlockerEvenWhileActionIsTemporarilyBlocked()
    {
        var readiness = new LadderBundleReadiness(
            IsReady: false,
            CanRepair: true,
            Status: "Ladder bundle is not downloaded.",
            Problems: ["Ladder bundle is not downloaded."]);

        var notice = LadderBlockerPresentation.Resolve(
            readiness,
            missingRequiredExtensions: [],
            loaderAvailable: true,
            loaderUnavailableReason: null,
            isActionBlocked: true,
            installType: InstallationType.BattleNet);

        Assert.Null(notice);
    }

    [Fact]
    public void MissingExtensionsLoaderUnavailableAndVerificationFailureProduceClearNotices()
    {
        var ready = new LadderBundleReadiness(true, true, "Ready", [], IsInstalled: true, RequiresBundleRepair: false);

        var extensionsNotice = LadderBlockerPresentation.Resolve(
            ready,
            missingRequiredExtensions: ["Server Saves"],
            loaderAvailable: true,
            loaderUnavailableReason: null,
            isActionBlocked: true,
            installType: InstallationType.BattleNet);
        Assert.NotNull(extensionsNotice);
        Assert.Equal("Extensions Required", extensionsNotice.ButtonTitle);
        Assert.Contains("Server Saves", extensionsNotice.BannerMessage);

        var loaderNotice = LadderBlockerPresentation.Resolve(
            ready,
            missingRequiredExtensions: [],
            loaderAvailable: false,
            loaderUnavailableReason: "Flatpak Steam is not supported for D2RLoader.",
            isActionBlocked: false,
            installType: InstallationType.Steam);
        Assert.NotNull(loaderNotice);
        Assert.Equal("Loader Unavailable", loaderNotice.ButtonTitle);
        Assert.Equal("Flatpak Steam unsupported", loaderNotice.ButtonSubtitle);

        var verificationNotice = LadderBlockerPresentation.Resolve(
            readiness: null,
            missingRequiredExtensions: [],
            loaderAvailable: true,
            loaderUnavailableReason: null,
            isActionBlocked: true,
            installType: InstallationType.BattleNet);
        Assert.NotNull(verificationNotice);
        Assert.Equal("Ladder Blocked", verificationNotice.ButtonTitle);
    }
}
