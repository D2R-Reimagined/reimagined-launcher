using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ReimaginedLauncher.HttpClients.Models;
using ReimaginedLauncher.Utilities;

namespace ReimaginedLauncher.Views.Launch;

/// <summary>
/// The staff local d2rds rig (see <see cref="LocalD2rdsRigService"/>): one click
/// starts a dedicated server and a ladder client on this PC. Admin and Moderator
/// accounts only, in Mod + D2RLoader mode, on Windows. The client runs on
/// D2RLoader (its game browser) or on the Reimagined Loader (ReimaginedHost.exe,
/// with lobby-bridge in Battle.net lobby mode); the server is D2RLoader either way.
/// </summary>
public partial class LaunchView
{
    private static readonly TimeSpan LocalRigServerStartTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan LocalRigClientStartTimeout = TimeSpan.FromMinutes(1);

    private bool _localRigBusy;          // preparing or running
    private bool _localRigStopRequested;
    private HashSet<int> _localRigServer = [];
    private HashSet<int> _localRigClient = [];
    private string? _localRigStatus;
    private IReadOnlyDictionary<string, string?> _localRigConfigs = new Dictionary<string, string?>();

    /// <summary>
    /// The profile as a ladder launch of the staff ladder sees it: what the
    /// launcher's own plugin config steps and launch arguments read.
    /// </summary>
    private static InstallationProfile LocalRigProfile(InstallationProfile profile, Guid ladderId) => new()
    {
        Type = profile.Type,
        LaunchExperience = LaunchExperience.Ladder,
        InstallDirectory = profile.InstallDirectory,
        IsInstallDirectoryValidated = profile.IsInstallDirectoryValidated,
        SelectedLadderId = ladderId,
        NoRumble = profile.NoRumble,
        ForceDesktop = profile.ForceDesktop,
        WindowedMode = profile.WindowedMode,
        NoSound = profile.NoSound
    };

    private void RefreshLocalRigPanel(InstallationProfile profile)
    {
        LocalRigPanel.IsVisible = OperatingSystem.IsWindows()
                                  && profile.Type != InstallationType.D2RMM
                                  && profile.LaunchExperience == LaunchExperience.Online
                                  && LocalD2rdsRigService.IsStaff(_launcherAuthenticationService.CurrentUser);
        if (!LocalRigPanel.IsVisible) return;

        var loader = MainWindow.Settings.LocalRigLoader;
        _localRigRefreshing = true;
        LocalRigLoaderComboBox.SelectedIndex = loader == LocalRigLoader.ReimaginedLoader ? 1 : 0;
        LocalRigLoaderComboBox.IsEnabled = !_localRigBusy;
        LocalRigRemoveDisableDebugCheckBox.IsChecked = MainWindow.Settings.LocalRigRemoveDisableDebug;
        LocalRigRemoveDisableDebugCheckBox.IsEnabled = !_localRigBusy;
        _localRigRefreshing = false;
        var problem = _localRigBusy ? null : LocalD2rdsRigService.Problem(profile.InstallDirectory, loader);
        LocalRigStatusText.Text = _localRigStatus
                                  ?? problem
                                  ?? (loader == LocalRigLoader.ReimaginedLoader
                                      ? "Runs a d2rds and a Reimagined Loader client (Battle.net lobby) from your mods\\Reimagined against "
                                      : "Runs a d2rds and a ladder client from your mods\\Reimagined against ")
                                  + _apiHttpClient.BaseAddress.GetLeftPart(UriPartial.Authority) + ".";
        LocalRigStartButton.Content = _localRigBusy && _localRigServer.Count > 0 ? "Stop local test" : "Start local server + game";
        LocalRigStartButton.IsEnabled = _localRigBusy
            ? _localRigServer.Count > 0
            : problem is null && !_isLaunching && !MainWindow.IsInstallInProgress && !MainWindow.IsGameRunning();
    }

    private bool _localRigRefreshing;

    private async void OnLocalRigLoaderChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_localRigRefreshing || _localRigBusy || LocalRigLoaderComboBox.SelectedIndex < 0) return;
        var loader = LocalRigLoaderComboBox.SelectedIndex == 1 ? LocalRigLoader.ReimaginedLoader : LocalRigLoader.D2RLoader;
        if (MainWindow.Settings.LocalRigLoader == loader) return;
        MainWindow.Settings.LocalRigLoader = loader;
        _localRigStatus = null;
        await SettingsManager.SaveAsync(MainWindow.Settings);
        RefreshLocalRigPanel(MainWindow.Settings.CurrentProfile);
    }

    private async void OnLocalRigRemoveDisableDebugChanged(object? sender, RoutedEventArgs e)
    {
        if (_localRigRefreshing || _localRigBusy) return;
        var removeDisableDebug = LocalRigRemoveDisableDebugCheckBox.IsChecked == true;
        if (MainWindow.Settings.LocalRigRemoveDisableDebug == removeDisableDebug) return;
        MainWindow.Settings.LocalRigRemoveDisableDebug = removeDisableDebug;
        await SettingsManager.SaveAsync(MainWindow.Settings);
    }

    private void SetLocalRigStatus(string? status)
    {
        _localRigStatus = status;
        if (status is not null) LaunchDiagnostics.Log($"local d2rds rig: {status}");
        RefreshLocalRigPanel(MainWindow.Settings.CurrentProfile);
    }

    private async void OnLocalRigStartClick(object? sender, RoutedEventArgs e)
    {
        if (_localRigBusy)
        {
            if (_localRigServer.Count == 0) return;
            StopLocalRig();
            return;
        }

        await StartLocalRigAsync();
    }

    // Processes not seen yet are stopped by StartLocalRigAsync or WatchLocalRigAsync.
    private void StopLocalRig()
    {
        _localRigStopRequested = true;
        SetLocalRigStatus("Stopping the local test...");
        LocalD2rdsRigService.Stop(_localRigClient.Concat(_localRigServer));
    }

    private void ThrowIfLocalRigStopRequested()
    {
        if (_localRigStopRequested) throw new OperationCanceledException();
    }

#if DEBUG
    // Navigation makes a new view; the one that started the rig keeps its state.
    private static LaunchView? _localRigOwner;

    internal static LaunchView? LocalRigOwner => _localRigOwner;

    internal bool CanStartLocalRig => !(_localRigOwner ?? this)._localRigBusy
                                      && LocalRigBlocker(MainWindow.Settings.CurrentProfile) is null;

    /// <summary>Answers <see cref="LocalRigCommand"/>, for tools that start the rig without its button.</summary>
    internal LocalRigReport RunLocalRigAction(LocalRigAction action)
    {
        var owner = _localRigOwner ?? this;
        switch (action)
        {
            case LocalRigAction.Start when !owner._localRigBusy:
                if (LocalRigBlocker(MainWindow.Settings.CurrentProfile) is { } blocker) return LocalRigReport.Blocked(blocker);
                _ = StartLocalRigAsync();
                owner = this;
                break;
            case LocalRigAction.Stop when owner._localRigBusy:
                owner.StopLocalRig();
                break;
        }
        return LocalRigReport.From(owner._localRigBusy, owner._isLaunching, owner._localRigStatus);
    }

    private string? LocalRigBlocker(InstallationProfile profile)
    {
        if (!OperatingSystem.IsWindows() || profile.Type == InstallationType.D2RMM)
            return "The local test needs a D2R installation on Windows.";
        if (!LocalD2rdsRigService.IsStaff(_launcherAuthenticationService.CurrentUser))
            return "Sign in to the launcher with a staff account.";
        if (profile.LaunchExperience != LaunchExperience.Online)
            return "Choose the Online experience in the launcher.";
        if (_isLaunching || MainWindow.IsInstallInProgress || MainWindow.IsGameRunning())
            return "Close the game (and any server) first.";
        return LocalD2rdsRigService.Problem(profile.InstallDirectory, MainWindow.Settings.LocalRigLoader);
    }
#endif

    private async Task StartLocalRigAsync()
    {
        var profile = MainWindow.Settings.CurrentProfile;
        var install = profile.InstallDirectory;
        var loader = MainWindow.Settings.LocalRigLoader;
        if (_isLaunching || MainWindow.IsInstallInProgress || MainWindow.IsGameRunning())
        {
            Notifications.SendNotification("Close the game (and any server) before starting a local d2rds test.", "Warning");
            return;
        }
        if (LocalD2rdsRigService.Problem(install, loader) is { } problem)
        {
            Notifications.SendNotification(problem, "Warning");
            return;
        }

        _localRigBusy = true;
        _localRigStopRequested = false;
        _isLaunching = true;
#if DEBUG
        _localRigOwner = this;
#endif
        _localRigServer = [];
        _localRigClient = [];
        GameSessionToken? gameToken = null;
        var handedOff = false;
        using var http = new HttpClient();
        try
        {
            SetLocalRigStatus("Checking for a server already running...");
            if (await LocalD2rdsRigService.IsServerUpAsync(http))
                throw new InvalidOperationException(
                    $"A d2rds already answers on 127.0.0.1:{LocalD2rdsRigService.ServerApiPort}. Close it first.");

            var accessToken = await _launcherAuthenticationService.GetAccessTokenAsync()
                              ?? throw new InvalidOperationException("Sign in to your Reimagined account first.");
            SetLocalRigStatus("Starting a staff test session...");
            var session = await _apiHttpClient.StartStaffTestSessionAsync(LadderBundleService.LauncherVersion, accessToken);
            var apiBase = _apiHttpClient.BaseAddress.GetLeftPart(UriPartial.Authority);
            SetLocalRigStatus("Sending your mod's tables to the API...");
            var tables = await Task.Run(() => LocalD2rdsRigService.PackTables(install!));
            await _apiHttpClient.UploadStaffTestTablesAsync(tables, accessToken);

            // No player session while the server starts: the server shares this
            // install, and its plugins must not take the player's. server-saves
            // goes back to disabled too - enabled with no session it refuses to
            // load, and a shared plugin the server lacks turns every client away
            // ("unexpected shared plugin mod:server-saves"). It is enabled for
            // the client once the server is up.
            GameSessionSecretsService.Delete(install);
            await GameSessionSecretsService.ScrubPluginConfigsAsync(install);

            gameToken = await _launcherAuthenticationService.CreateGameTokenAsync()
                        ?? throw new InvalidOperationException("The API did not issue a game session token.");
            var cosmeticSnapshot = await _apiHttpClient.GetCosmeticSnapshotAsync(gameToken.AccessToken);

            SetLocalRigStatus("Mirroring mods\\Reimagined into mods\\ReimaginedLadder...");
            var rlOnly = loader == LocalRigLoader.ReimaginedLoader;
            var removeDisableDebug = MainWindow.Settings.LocalRigRemoveDisableDebug;
            var mirror = await Task.Run(() => LocalD2rdsRigService.Mirror(install!, removeDisableDebug,
                cosmeticSnapshot: loader == LocalRigLoader.ReimaginedLoader && _apiHttpClient.BaseAddress.IsLoopback
                    ? cosmeticSnapshot : null));
            LaunchDiagnostics.Log($"local d2rds rig: mirror copied {mirror.Copied}, kept {mirror.Unchanged}, removed {mirror.Removed} file(s).");
            if (!await ServerSavesConfigService.DisableAsync(install, rlOnly: rlOnly))
                throw new InvalidOperationException("server-saves.toml could not be reset before the server starts.");
            LocalD2rdsRigService.WriteServerConfig(install!, apiBase, battleNetJoins: rlOnly);
            LocalD2rdsRigService.WriteServerSecret(install!, session.ServerKey);
            // D2RLoader's log carries the environment fingerprint its game browser
            // lists by; a Reimagined Loader server is joined through the Battle.net lobby.
            if (!rlOnly)
                D2RLoaderService.EnableExtensionDetailLogs(install!);
            D2RLoaderService.SetDefaultMod(
                install!,
                LaunchExperience.Ladder,
                rlOnly ? LadderLoaderType.ReimaginedLoader : LadderLoaderType.D2RLoader);

            var saves = await LadderSaveDirectoryService.PrepareAsync(install, session.LadderId, session.LadderName);
            if (saves.DirectoryPath is null)
                throw new InvalidOperationException(saves.ErrorMessage ?? "The ladder save folder could not be prepared.");

            ThrowIfLocalRigStopRequested();
            SetLocalRigStatus("Starting the local d2rds (its console opens)...");
            var beforeServer = LocalD2rdsRigService.GameProcessIds();
            using (Process.Start(LocalD2rdsRigService.ServerStartInfo(install!, loader))) { }
            var serverDeadline = DateTime.UtcNow + LocalRigServerStartTimeout;
            while (!_localRigStopRequested && !await LocalD2rdsRigService.IsServerUpAsync(http))
            {
                if (DateTime.UtcNow > serverDeadline)
                {
                    _localRigServer = LocalD2rdsRigService.GameProcessIds();
                    _localRigServer.ExceptWith(beforeServer);
                    throw new TimeoutException(rlOnly
                        ? "The local d2rds did not come up within 3 minutes; see mods\\ReimaginedLadder\\rl\\logs\\d2rds.log."
                        : "The local d2rds did not come up within 3 minutes; see mods\\ReimaginedLadder\\d2rloader\\logs\\d2rds.log.");
                }
                await Task.Delay(1000);
            }
            _localRigServer = LocalD2rdsRigService.GameProcessIds();
            _localRigServer.ExceptWith(beforeServer);
            ThrowIfLocalRigStopRequested();

            SetLocalRigStatus("Server up; starting the game...");
            var statusSessionId = Guid.NewGuid().ToString("N");
            if (!await ServerSavesConfigService.EnableAsync(install, new ServerSavesLaunchSettings(
                    apiBase, gameToken.AccessToken, session.LadderId, session.LaunchTicket, statusSessionId), rlOnly: rlOnly))
                throw new InvalidOperationException("The server-saves configuration could not be written.");
            // Every plugin that talks to the API talks to this one, as on a ladder
            // launch (2026-10-25: without this, chat, portals and cosmetics sent
            // the local token to production and logged "login expired").
            var rigProfile = LocalRigProfile(profile, session.LadderId);
            await ConfigureGlobalChatAsync(rigProfile, gameToken.AccessToken, rlOnly);
            await ConfigureHardcoreDeathsAsync(rigProfile, gameToken.AccessToken, rlOnly);
            await ConfigureTradeNotificationsAsync(rigProfile, gameToken.AccessToken, rlOnly);
            await ConfigureTradePriceCheckAsync(rigProfile, gameToken.AccessToken, rlOnly);
            await ConfigureAsyncTradeAsync(rigProfile, gameToken.AccessToken, rlOnly);
            await ConfigureReimaginedFeedbackAsync(rigProfile, gameToken.AccessToken, rlOnly);
            await ConfigureAnnouncementsAsync(rigProfile, gameToken.AccessToken, rlOnly);
            await ConfigureSupporterPortalsAsync(rigProfile, gameToken.AccessToken, rlOnly);
            var configs = new Dictionary<string, string?>(await LocalD2rdsRigService.PointAtApiAsync(install!, apiBase, rlOnly),
                StringComparer.OrdinalIgnoreCase);
            if (loader == LocalRigLoader.ReimaginedLoader)
            {
                // lobby-bridge reads lobby_mode from its own config: Battle.net for this
                // session, put back when it ends (a later D2RLoader ladder launch shares it).
                foreach (var (path, text) in await LocalD2rdsRigService.UseBattleNetLobbyAsync(install!))
                    configs[path] = text;
            }
            _localRigConfigs = configs;

            if (!await GameSessionSecretsService.WriteAsync(install, new GameSessionSecrets(
                    gameToken.AccessToken, gameToken.ExpiresAtUtc, session.LaunchTicket, statusSessionId, cosmeticSnapshot)))
                throw new InvalidOperationException("The session file could not be written.");

            ThrowIfLocalRigStopRequested();
            var beforeClient = LocalD2rdsRigService.GameProcessIds();
            var clientStart = loader == LocalRigLoader.ReimaginedLoader
                ? LocalD2rdsRigService.ReimaginedClientStartInfo(install!, rigProfile)
                : LocalD2rdsRigService.ClientStartInfo(install!, rigProfile);
            LaunchDiagnostics.Log("local d2rds rig: client " + clientStart.FileName + " "
                                  + (clientStart.ArgumentList.Count > 0 ? string.Join(" ", clientStart.ArgumentList) : clientStart.Arguments));
            using (Process.Start(clientStart)) { }
            handedOff = true;
            SetLocalRigStatus(loader == LocalRigLoader.ReimaginedLoader
                ? $"Running on {session.LadderName} (Reimagined Loader): Multiplayer opens the Battle.net lobby; Create Game makes the game on your local server. Closing the game stops the server."
                : $"Running on {session.LadderName}: Multiplayer > Host makes the game on your local server. Closing the game stops the server.");
            _ = WatchLocalRigAsync(install!, beforeClient, gameToken);
        }
        catch (OperationCanceledException) when (_localRigStopRequested)
        {
            LocalD2rdsRigService.Stop(_localRigServer);
            SetLocalRigStatus("Local test stopped before the game started.");
        }
        catch (Exception exception)
        {
            LaunchDiagnostics.LogException("local d2rds rig failed", exception);
            Notifications.SendNotification(exception.Message, "Local d2rds test");
            LocalD2rdsRigService.Stop(_localRigServer);
            SetLocalRigStatus("Failed: " + exception.Message);
        }
        finally
        {
            if (!handedOff)
            {
                LocalD2rdsRigService.RestoreConfigs(_localRigConfigs);
                _localRigConfigs = new Dictionary<string, string?>();
                GameSessionSecretsService.Delete(install);
                if (gameToken is not null) _ = _launcherAuthenticationService.RevokeGameTokenAsync(gameToken);
                _localRigBusy = false;
                _localRigServer = [];
            }
            _isLaunching = false;
            RefreshInstallDirectoryState();
        }
    }

    /// <summary>
    /// Until the client closes - its game processes are the ones that appeared
    /// after it was started - then the server goes too, and the session with it.
    /// </summary>
    private async Task WatchLocalRigAsync(string install, HashSet<int> beforeClient, GameSessionToken gameToken)
    {
        var started = DateTime.UtcNow;
        try
        {
            while (true)
            {
                await Task.Delay(2000);
                var running = LocalD2rdsRigService.GameProcessIds();
                var client = running.Where(id => !beforeClient.Contains(id) && !_localRigServer.Contains(id)).ToHashSet();
                _localRigClient.UnionWith(client);
                if (_localRigStopRequested) LocalD2rdsRigService.Stop(client);
                if (client.Count > 0) continue;
                if (!_localRigStopRequested && _localRigClient.Count == 0 && DateTime.UtcNow - started < LocalRigClientStartTimeout) continue;
                break;
            }
        }
        finally
        {
            LocalD2rdsRigService.Stop(_localRigServer);
            LocalD2rdsRigService.RestoreConfigs(_localRigConfigs);
            _localRigConfigs = new Dictionary<string, string?>();
            GameSessionSecretsService.Delete(install);
            _ = _launcherAuthenticationService.RevokeGameTokenAsync(gameToken);
            _localRigBusy = false;
            _localRigServer = [];
            _localRigClient = [];
            SetLocalRigStatus("Local test ended; the server was stopped.");
            RefreshInstallDirectoryState();
        }
    }
}
