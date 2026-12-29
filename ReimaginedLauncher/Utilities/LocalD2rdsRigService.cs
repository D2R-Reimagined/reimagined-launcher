using ReimaginedLauncher.HttpClients;
using ReimaginedLauncher.HttpClients.Models;
using System.Buffers.Text;
using System.Globalization;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ReimaginedLauncher.Utilities;

public sealed record LocalRigMirrorResult(int Copied, int Unchanged, int Removed);

/// <summary>Which loader runs the local rig's game client (the server is always D2RLoader).</summary>
public enum LocalRigLoader
{
    /// <summary>D2RLoader.exe and its game browser (the production lobby).</summary>
    D2RLoader,

    /// <summary>The Reimagined Loader's ReimaginedHost.exe with lobby-bridge in Battle.net lobby mode.</summary>
    ReimaginedLoader
}

/// <summary>
/// The staff local d2rds rig: a dedicated server and a ladder client on this PC,
/// from the same files, against the launcher's API.
/// </summary>
/// <remarks>
/// The player's own mods\Reimagined - plugins built from source, d2rl-d2rds.dll
/// included - is mirrored into mods\ReimaginedLadder, so both processes run the
/// ladder's mod identity and hash to the same environment (D2RLoader refuses a
/// join otherwise). The server is that folder started with -d2rds, which the
/// d2rds plugin turns into a headless server and every other plugin treats as a
/// server (no player session). The client is the same folder as a ladder
/// launch: lobby-bridge lists and hosts through the API, Host lands on the
/// local server, and server-saves plus the server's save authority carry the
/// characters, as on a real ladder. The API side (staff-test/session) gives the
/// staff member a hidden ladder of their own whose only server is this one.
///
/// The mirror replaces a signed ladder package in mods\ReimaginedLadder; Ladder
/// mode then offers Update, which restores it from the launcher's cache.
/// </remarks>
public static class LocalD2rdsRigService
{
    public const int ServerApiPort = 8080;
    public const int ServerGamePort = 4000;
    private static readonly string[] StaffRoles = ["Admin", "Moderator"];

    // Never mirrored, never removed: the launcher writes configs (some hold
    // tokens), logs are the game's, ladder-disabled is the extension policy's.
    // rl/config and rl/logs are the Reimagined Loader's own: native plugins keep
    // their settings and logs there, and a hand-edited setting must outlive a start.
    private static readonly string[] KeptPrefixes =
        ["d2rloader/config/", "d2rloader/logs/", "d2rloader/ladder-disabled/", "rl/config/", "rl/logs/"];
    private static readonly string[] SkippedExtensions = [".pdb", ".ilk", ".exp", ".lib", ".bak", ".tmp"];

    // Plugins that talk to the API but have no launcher config step: pointed at
    // this API for a rig session, then put back (see PointAtApiAsync).
    private static readonly string[] UnmanagedApiPlugins = ["supporter-mtx", "reimagined-online-count"];
    private static readonly (string Id, string LegacyFileName)[] RequiredPlugins =
    [
        ("d2rds", "d2rl-d2rds.dll"),
        ("server-saves", "d2rl-server-saves.dll"),
        ("lobby-bridge", "d2rl-lobby-bridge.dll")
    ];

    public static bool IsStaff(ReimaginedUserResponse? user)
        => user?.Roles?.Any(role => StaffRoles.Contains(role, StringComparer.OrdinalIgnoreCase)) == true;

    public static string SourceRoot(string installDirectory) => Path.Combine(installDirectory, "mods", ModInstallationPaths.NormalModName);

    /// <summary>
    /// The Reimagined Loader's four shipping files (reimagined-loader scriptsuild-dist.ps1
    /// stages them in out\dist), copied into the D2R folder. Its core is D2RRCore.dll, so
    /// it sits beside D2RLoader.exe and D2RLoader's own D2RCore.dll.
    /// </summary>
    public static readonly string[] ReimaginedLoaderFiles =
        ["ReimaginedHost.exe", "ReimaginedHost.rlpk", "D2RRCore.dll", "ReimaginedHostRunner.dll", "ReimaginedRuntime.dll"];

    private static readonly string[] ReimaginedLoaderBaseFiles =
        ["ReimaginedHost.exe", "D2RRCore.dll", "ReimaginedHostRunner.dll", "ReimaginedRuntime.dll"];

    // The packed container (ReimaginedHost.rlpk sidecar, or legacy overlay-packed ReimaginedHost.exe)
    // carries the engine (about 18 MB); an unpacked dev host is ~72 KB and will not start without
    // --unpatched-engine or --package-host.
    internal const long PackedHostMinimumBytes = 1024 * 1024;

    /// <summary>Why the rig cannot start with this loader, or null.</summary>
    public static string? Problem(string? installDirectory, LocalRigLoader loader)
    {
        // The Reimagined Loader rig runs server and client on ReimaginedHost.exe:
        // D2RLoader.exe need not be installed at all.
        if (loader == LocalRigLoader.ReimaginedLoader)
        {
            if (string.IsNullOrWhiteSpace(installDirectory) || !File.Exists(Path.Combine(installDirectory, "D2R.exe")))
                return "Select a D2R installation.";
            return ReimaginedLoaderProblem(installDirectory) ?? PluginProblem(installDirectory, allowNativeRlPlugins: true);
        }
        return Problem(installDirectory);
    }

    /// <summary>Why the D2R folder cannot run the Reimagined Loader client, or null when its files are there.</summary>
    public static string? ReimaginedLoaderProblem(string installDirectory)
    {
        var sidecarPath = Path.Combine(installDirectory, "ReimaginedHost.rlpk");
        var hostPath = Path.Combine(installDirectory, "ReimaginedHost.exe");
        var hasSidecar = File.Exists(sidecarPath);
        var hasLegacyPackedHost = !hasSidecar && File.Exists(hostPath)
            && new FileInfo(hostPath).Length >= PackedHostMinimumBytes;

        var requiredFiles = hasLegacyPackedHost ? ReimaginedLoaderBaseFiles : ReimaginedLoaderFiles;
        var missing = requiredFiles.Where(name => !File.Exists(Path.Combine(installDirectory, name))).ToArray();
        if (missing.Length > 0)
            return $"The D2R folder is missing {string.Join(", ", missing)}. Copy the Reimagined Loader's 5 files from "
                   + @"reimagined-loader out\dist (scripts\build-dist.ps1) into it.";

        if (hasSidecar)
        {
            if (new FileInfo(sidecarPath).Length < PackedHostMinimumBytes)
                return @"The D2R folder's ReimaginedHost.rlpk is incomplete; copy the packed files from reimagined-loader out\dist.";
            return null;
        }

        if (new FileInfo(hostPath).Length < PackedHostMinimumBytes)
            return @"The D2R folder's ReimaginedHost.exe is the unpacked dev host and ReimaginedHost.rlpk is missing; copy the packed files from reimagined-loader out\dist.";
        return null;
    }

    /// <summary>Why the D2RLoader rig cannot start from this install, or null.</summary>
    public static string? Problem(string? installDirectory)
    {
        if (string.IsNullOrWhiteSpace(installDirectory) || !File.Exists(Path.Combine(installDirectory, "D2RLoader.exe")))
            return "Select a D2R installation with D2RLoader installed.";
        return PluginProblem(installDirectory, allowNativeRlPlugins: false);
    }

    /// <summary>Why mods\Reimagined lacks the rig's plugins, or null.</summary>
    private static string? PluginProblem(string installDirectory, bool allowNativeRlPlugins)
    {
        var source = SourceRoot(installDirectory);
        var legacyPlugins = Path.Combine(source, "d2rloader", "plugins");
        var nativePlugins = Path.Combine(source, "rl", "plugins");
        if (!allowNativeRlPlugins)
        {
            if (!Directory.Exists(legacyPlugins))
                return "mods\\Reimagined is not installed; the rig runs your local Reimagined.";
            var legacyMissing = RequiredPlugins
                .Where(plugin => !File.Exists(Path.Combine(legacyPlugins, plugin.LegacyFileName)))
                .Select(plugin => plugin.LegacyFileName)
                .ToArray();
            return legacyMissing.Length == 0
                ? null
                : $"mods\\Reimagined\\d2rloader\\plugins is missing {string.Join(", ", legacyMissing)}"
                  + (legacyMissing.Contains("d2rl-d2rds.dll") ? " (scripts\\setup-local-d2rds.ps1 in d2rl-plugins installs it)." : ".");
        }

        if (!Directory.Exists(legacyPlugins) && !Directory.Exists(nativePlugins))
            return "mods\\Reimagined is not installed; the rig runs your local Reimagined.";
        var missing = RequiredPlugins
            .Where(plugin => !File.Exists(Path.Combine(legacyPlugins, plugin.LegacyFileName))
                             && !File.Exists(Path.Combine(nativePlugins, $"{plugin.Id}.rlplugin.dll")))
            .Select(plugin => plugin.LegacyFileName)
            .ToArray();
        return missing.Length == 0
            ? null
            : $"mods\\Reimagined\\rl\\plugins (or d2rloader\\plugins) is missing {string.Join(", ", missing)}"
              + (missing.Contains("d2rl-d2rds.dll") ? " (scripts\\setup-local-d2rds.ps1 in d2rl-plugins installs it)." : ".");
    }

    // Display-only hint from the local API. The host still verifies the unchanged snapshot.
    internal static string? PlayerRigName(string? snapshot)
    {
        if (snapshot is null || !ReimaginedApiHttpClient.IsCosmeticSnapshotToken(snapshot)) return null;
        var separator = snapshot.IndexOf('.');
        if (separator <= 0 || separator == snapshot.Length - 1) return null;
        var payload = snapshot.AsSpan(0, separator);
        if (!Base64Url.IsValid(payload)) return null;
        var fields = Encoding.ASCII.GetString(Base64Url.DecodeFromChars(payload)).Split('|');
        if (fields.Length != 3 || fields[0] != "mtx1"
            || !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var expiry)
            || expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return null;

        var mask = 0;
        foreach (var entry in fields[2].Split(','))
        {
            mask |= entry switch
            {
                "wisp=vesper-wings" => 1,
                "wisp=oathbreakers" => 2,
                "aura=fault-orbit" => 4,
                "aura=cinder-moths" => 8,
                "preview=all" => 16,
                _ => 0
            };
        }
        if ((mask & 16) != 0) return "preview_all";
        return mask switch
        {
            1 => "vesper_wings",
            2 => "oathbreakers",
            4 => "fault_orbit",
            5 => "vesper_wings_fault_orbit",
            6 => "oathbreakers_fault_orbit",
            8 => "cinder_moths",
            9 => "vesper_wings_cinder_moths",
            10 => "oathbreakers_cinder_moths",
            _ => null
        };
    }

    private static bool IsPlayerDefinition(string relative) => relative is
        "Reimagined.mpq/data/hd/character/player/amazon.json" or
        "Reimagined.mpq/data/hd/character/player/assassin.json" or
        "Reimagined.mpq/data/hd/character/player/barbarian.json" or
        "Reimagined.mpq/data/hd/character/player/druid.json" or
        "Reimagined.mpq/data/hd/character/player/necromancer.json" or
        "Reimagined.mpq/data/hd/character/player/paladin.json" or
        "Reimagined.mpq/data/hd/character/player/sorceress.json" or
        "Reimagined.mpq/data/hd/character/player/warlock.json";

    /// <summary>
    /// Makes mods\ReimaginedLadder an exact copy of mods\Reimagined, but for the
    /// kept folders and local player definitions selected by the test loadout.
    /// </summary>
    /// <param name="removeDisableDebug">
    /// When true, skips copying <c>data/global/.DISABLE_DEBUG</c> from mods\Reimagined
    /// and removes any copy already in mods\ReimaginedLadder so debug tools and the
    /// developer console are available. When false, copies or preserves the marker so
    /// the local rig behaves like a player session.
    /// </param>
    /// <param name="cosmeticSnapshot">Local test only. Stage equipped HD models before the server and client load.</param>
    public static LocalRigMirrorResult Mirror(string installDirectory, bool removeDisableDebug = true,
        CancellationToken cancellationToken = default, string? cosmeticSnapshot = null)
    {
        var source = SourceRoot(installDirectory);
        var target = ModInstallationPaths.LadderModRoot(installDirectory);
        var rigName = PlayerRigName(cosmeticSnapshot);
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int copied = 0, unchanged = 0, removed = 0;
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, file).Replace('\\', '/');
            if (IsKept(relative)
                || (removeDisableDebug && IsDisableDebugMarker(relative))
                || SkippedExtensions.Contains(Path.GetExtension(relative), StringComparer.OrdinalIgnoreCase)) continue;
            var ladderRelative = LadderRelative(relative);
            wanted.Add(ladderRelative);
            var destination = Path.Combine(target, ladderRelative.Replace('/', Path.DirectorySeparatorChar));
            // Players can load by canonical class path without a unit asset event.
            var player = IsPlayerDefinition(relative);
            var selected = file;
            if (player && rigName is not null)
            {
                var variant = Path.Combine(Path.GetDirectoryName(file)!, $"{Path.GetFileNameWithoutExtension(file)}_mtx_{rigName}.json");
                if (File.Exists(variant)) selected = variant;
                LaunchDiagnostics.Log($"local d2rds rig: {Path.GetFileName(file)} uses {Path.GetFileName(selected)}");
            }
            var from = new FileInfo(selected);
            var to = new FileInfo(destination);
            if (to.Exists && to.Length == from.Length && to.LastWriteTimeUtc == from.LastWriteTimeUtc
                && (!player || File.ReadAllBytes(selected).AsSpan().SequenceEqual(File.ReadAllBytes(destination))))
            {
                unchanged++;
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(selected, destination, overwrite: true);
            File.SetLastWriteTimeUtc(destination, from.LastWriteTimeUtc);
            copied++;
        }

        foreach (var file in Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).ToArray())
        {
            var relative = Path.GetRelativePath(target, file).Replace('\\', '/');
            if (IsKept(relative)
                || (!removeDisableDebug && IsDisableDebugMarker(relative))
                || wanted.Contains(relative)) continue;
            File.Delete(file);
            removed++;
        }

        return new LocalRigMirrorResult(copied, unchanged, removed);
    }

    /// <summary>
    /// Every excel table of the local mod, zipped flat. The API keeps the ones its
    /// save parser reads and checks this ladder's saves against them; its own
    /// built-in copy trails the mod (2026-10-25: "Stat ID 449 out of range"
    /// refused every save the server wrote).
    /// </summary>
    public static byte[] PackTables(string installDirectory)
    {
        var excel = Path.Combine(SourceRoot(installDirectory), ModInstallationPaths.NormalModName + ".mpq", "data", "global", "excel");
        if (!Directory.Exists(excel)) throw new DirectoryNotFoundException($"{excel} is missing; the local mod has no excel tables.");
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in Directory.EnumerateFiles(excel, "*.txt", SearchOption.TopDirectoryOnly))
            {
                archive.CreateEntryFromFile(file, Path.GetFileName(file), CompressionLevel.Optimal);
            }
        }

        return stream.ToArray();
    }

    /// <summary>
    /// Points the plugins with no launcher config step at this API, in the ladder
    /// folder. Returns their configs as they were, for <see cref="RestoreConfigs"/>
    /// when the session ends - so a real ladder launch afterwards is not left
    /// talking to a local API.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string?>> PointAtApiAsync(
        string installDirectory,
        string apiBaseUrl,
        bool rlOnly = false)
    {
        var originals = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var value = D2RLoaderPluginPackage.Quote(D2RLoaderPluginPackage.NormalizeBaseUrl(apiBaseUrl));
        var header = $"# Written by the Reimagined launcher for a local d2rds test.{Environment.NewLine}";
        var ladderRoot = ModInstallationPaths.LadderModRoot(installDirectory);
        var targets = rlOnly
            ? new[] { ("rl", ".rlplugin.dll") }
            : new[] { ("d2rloader", ".dll"), ("rl", ".rlplugin.dll") };
        foreach (var id in UnmanagedApiPlugins)
        {
            foreach (var (loaderFolder, suffix) in targets)
            {
                var fileName = loaderFolder == "rl" ? $"{id}{suffix}" : $"d2rl-{id}{suffix}";
                if (!File.Exists(Path.Combine(ladderRoot, loaderFolder, "plugins", fileName))) continue;
                var path = Path.Combine(ladderRoot, loaderFolder, "config", id + ".toml");
                var existing = File.Exists(path) ? await File.ReadAllTextAsync(path) : null;
                originals[path] = existing;
                var seed = existing;
                if (seed is null && rlOnly)
                {
                    var legacyPath = Path.Combine(ladderRoot, "d2rloader", "config", id + ".toml");
                    if (File.Exists(legacyPath)) seed = await File.ReadAllTextAsync(legacyPath);
                }
                var updated = D2RLoaderPluginPackage.UpsertScalar(seed ?? header, "api_base_url", value);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, updated, new UTF8Encoding(false));
            }
        }

        return originals;
    }

    public static void RestoreConfigs(IReadOnlyDictionary<string, string?> originals)
    {
        foreach (var (path, text) in originals)
        {
            try
            {
                if (text is null) File.Delete(path);
                else File.WriteAllText(path, text, new UTF8Encoding(false));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                LaunchDiagnostics.Log($"local d2rds rig: could not restore {path}: {exception.Message}");
            }
        }
    }

    internal static bool IsKept(string relativePath)
        => KeptPrefixes.Any(prefix => relativePath.Replace('\\', '/').StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    internal static bool IsDisableDebugMarker(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/');
        return normalized.Equals("data/global/.DISABLE_DEBUG", StringComparison.OrdinalIgnoreCase)
               || normalized.Equals(ModInstallationPaths.NormalModName + ".mpq/data/global/.DISABLE_DEBUG", StringComparison.OrdinalIgnoreCase)
               || normalized.Equals(ModInstallationPaths.LadderModName + ".mpq/data/global/.DISABLE_DEBUG", StringComparison.OrdinalIgnoreCase);
    }

    // mods\Reimagined's Reimagined.mpq is ReimaginedLadder.mpq in the ladder folder.
    internal static string LadderRelative(string relativePath)
        => ModInstallationPaths.ToLadderPath("mods/Reimagined/" + relativePath)["mods/ReimaginedLadder/".Length..];

    /// <summary>
    /// d2rds.toml in the ladder folder: dormant unless the process has -d2rds, then
    /// a server for this API with server-authoritative saves and no games of its
    /// own (Host makes them). Every player who joins is a cheat operator, as the
    /// host's `op` would make them; a headless server has nobody to type it.
    /// </summary>
    /// <param name="battleNetJoins">
    /// The client is the Reimagined Loader in Battle.net lobby mode. d2rds then takes
    /// Battle.net join tokens, which switches D2RCore's environment handshake off for the
    /// whole process (bnet_join.cpp): every D2RLoader client would time out waiting for
    /// "host acceptance". So it is on only for a Reimagined Loader rig.
    /// </param>
    public static void WriteServerConfig(string installDirectory, string apiBaseUrl, bool battleNetJoins = false)
    {
        if (apiBaseUrl.IndexOfAny(['"', '\\', '\r', '\n']) >= 0) throw new ArgumentException("The API address cannot be written to d2rds.toml.");
        var ladderModRoot = ModInstallationPaths.LadderModRoot(installDirectory);

        var rlConfigPath = Path.Combine(ladderModRoot, "rl", "config", "d2rds.toml");
        var legacyConfigPath = Path.Combine(ladderModRoot, "d2rloader", "config", "d2rds.toml");

        void WriteConfigAt(string path, string? fallbackReadPath = null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Diagnostic switches a staff member set by hand survive the rewrite (off otherwise).
            var previous = File.Exists(path)
                ? File.ReadAllText(path)
                : (fallbackReadPath is not null && File.Exists(fallbackReadPath) ? File.ReadAllText(fallbackReadPath) : string.Empty);
            var logPackets = KeptSwitch(previous, "log_packets");
            var captureJoinSaves = KeptSwitch(previous, "capture_join_saves");
            var config = $"""
                # Written by the Reimagined launcher for a staff local d2rds test.
                # Only a launch with -d2rds becomes a server; every other launch of this
                # folder leaves the plugin dormant.

                enabled = false
                dry_run = false
                verbose = true
                sentry = false
                authoritative_saves = true
                standing_games = false
                cheat_operators = true
                # Battle.net join tokens (Reimagined Loader client only: it turns off the
                # D2RLoader environment handshake for every client of this server).
                bnet_token_join = {(battleNetJoins ? "true" : "false")}
                # Diagnostics, kept from the previous file when set to true by hand.
                log_packets = {logPackets}
                capture_join_saves = {captureJoinSaves}

                [server]
                game_port = {ServerGamePort}
                api_port = {ServerApiPort}
                api_bind_address = "127.0.0.1"

                [game]
                game_version = 3
                max_players = 8
                level_diff = 255
                startup_game_name = ""
                startup_game_pass = ""

                [lobby]
                report_telemetry = false
                lobby_api_base_url = "{apiBaseUrl}"
                # The key is in reimagined-secrets\server.toml, outside the mod folder.
                lobby_server_key = ""

                [stash]
                server_tabs = 4

                """;
            File.WriteAllText(path, config.ReplaceLineEndings(Environment.NewLine), new UTF8Encoding(false));
        }

        if (battleNetJoins)
        {
            WriteConfigAt(rlConfigPath, legacyConfigPath);
            return;
        }

        WriteConfigAt(legacyConfigPath);

        var rlPluginPath = Path.Combine(ladderModRoot, "rl", "plugins", "d2rds.rlplugin.dll");
        if (File.Exists(rlPluginPath) || File.Exists(rlConfigPath))
        {
            WriteConfigAt(rlConfigPath);
        }
    }

    /// <summary>"true" when <paramref name="toml"/> sets <paramref name="key"/> = true, else "false".</summary>
    internal static string KeptSwitch(string toml, string key)
    {
        foreach (var raw in toml.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith(key, StringComparison.Ordinal)) continue;
            var rest = line[key.Length..].TrimStart();
            if (!rest.StartsWith('=')) continue;
            var value = rest[1..].Split('#')[0].Trim();
            return value == "true" ? "true" : "false";
        }
        return "false";
    }

    /// <summary>
    /// reimagined-secrets\server.toml: this session's server key, keeping any
    /// other line (a control API token) as it was.
    /// </summary>
    public static void WriteServerSecret(string installDirectory, string serverKey)
    {
        if (serverKey.Length == 0 || !serverKey.All(Uri.IsHexDigit)) throw new ArgumentException("The API issued an unexpected server key.");
        var path = Path.Combine(installDirectory, "reimagined-secrets", "server.toml");
        var lines = File.Exists(path)
            ? File.ReadAllLines(path).Where(line => !line.TrimStart().StartsWith("lobby_server_key", StringComparison.Ordinal)).ToList()
            : ["# This server's own secrets, read by d2rds. Outside mods\\ on purpose: D2RLoader hands a host's mod folder to joining players."];
        lines.Add($"lobby_server_key = \"{serverKey}\"");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, lines, new UTF8Encoding(false));
    }

    /// <summary>True when a d2rds control API answers on this PC.</summary>
    public static async Task<bool> IsServerUpAsync(HttpClient http, CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            using var response = await http.GetAsync($"http://127.0.0.1:{ServerApiPort}/api/status", timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>The game processes running now, by id.</summary>
    public static HashSet<int> GameProcessIds()
    {
        var ids = new HashSet<int>();
        foreach (var name in new[] { "D2R", "D2RLoader", "ReimaginedHost" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                ids.Add(process.Id);
                process.Dispose();
            }
        }

        return ids;
    }

    public static ProcessStartInfo ServerStartInfo(string installDirectory) => new(Path.Combine(installDirectory, "D2RLoader.exe"))
    {
        Arguments = $"-mod {ModInstallationPaths.LadderModName} -txt -d2rds",
        WorkingDirectory = installDirectory,
        UseShellExecute = false
    };

    /// <summary>
    /// The d2rds server on the Reimagined Loader: ReimaginedHost.exe with the same
    /// game arguments, so nothing of D2RLoader (D2RLoader.exe, D2RCore.dll) runs.
    /// </summary>
    public static ProcessStartInfo ReimaginedServerStartInfo(string installDirectory)
    {
        var info = new ProcessStartInfo(Path.Combine(installDirectory, "ReimaginedHost.exe"))
        {
            WorkingDirectory = installDirectory,
            UseShellExecute = false
        };
        info.ArgumentList.Add("--game-dir");
        info.ArgumentList.Add(installDirectory);
        info.ArgumentList.Add("--");
        foreach (var argument in ServerStartInfo(installDirectory).Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            info.ArgumentList.Add(argument);
        return info;
    }

    /// <summary>The server start for the rig's loader.</summary>
    public static ProcessStartInfo ServerStartInfo(string installDirectory, LocalRigLoader loader)
        => loader == LocalRigLoader.ReimaginedLoader ? ReimaginedServerStartInfo(installDirectory) : ServerStartInfo(installDirectory);

    public static ProcessStartInfo ClientStartInfo(string installDirectory, InstallationProfile profile) => new(Path.Combine(installDirectory, "D2RLoader.exe"))
    {
        Arguments = GameLauncherService.BuildLaunchParameters(new InstallationProfile
        {
            LaunchExperience = LaunchExperience.Ladder,
            NoRumble = profile.NoRumble,
            ForceDesktop = profile.ForceDesktop,
            WindowedMode = profile.WindowedMode,
            NoSound = profile.NoSound
        }),
        WorkingDirectory = installDirectory,
        UseShellExecute = false
    };

    /// <summary>
    /// The client on the Reimagined Loader: the packed host in the D2R folder, with the
    /// same game arguments a D2RLoader ladder launch gets.
    /// </summary>
    public static ProcessStartInfo ReimaginedClientStartInfo(string installDirectory, InstallationProfile profile)
    {
        var info = new ProcessStartInfo(Path.Combine(installDirectory, "ReimaginedHost.exe"))
        {
            WorkingDirectory = installDirectory,
            UseShellExecute = false
        };
        info.ArgumentList.Add("--game-dir");
        info.ArgumentList.Add(installDirectory);
        info.ArgumentList.Add("--");
        foreach (var argument in ClientStartInfo(installDirectory, profile).Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            info.ArgumentList.Add(argument);
        return info;
    }

    /// <summary>
    /// Puts lobby-bridge in the ladder folder into Battle.net lobby mode for a
    /// Reimagined Loader session. Returns the file as it was, for <see cref="RestoreConfigs"/>.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string?>> UseBattleNetLobbyAsync(string installDirectory)
    {
        var ladderRoot = ModInstallationPaths.LadderModRoot(installDirectory);
        var rlConfigPath = Path.Combine(ladderRoot, "rl", "config", LobbyBridgeConfigService.ConfigFileName);
        var legacyConfigPath = Path.Combine(ladderRoot, "d2rloader", "config", LobbyBridgeConfigService.ConfigFileName);

        var original = File.Exists(rlConfigPath) ? await File.ReadAllTextAsync(rlConfigPath) : null;
        var seed = original ?? (File.Exists(legacyConfigPath) ? await File.ReadAllTextAsync(legacyConfigPath) : null);
        Directory.CreateDirectory(Path.GetDirectoryName(rlConfigPath)!);
        await File.WriteAllTextAsync(rlConfigPath, WithLobbyMode(seed, "battlenet"), new UTF8Encoding(false));
        return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [rlConfigPath] = original
        };
    }

    /// <summary>The config text with its lobby_mode line set (replaced, or added at the end).</summary>
    internal static string WithLobbyMode(string? text, string mode)
    {
        var lines = (text ?? string.Empty).ReplaceLineEndings("\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        var setting = $"lobby_mode = \"{mode}\"";
        var index = lines.FindIndex(line => line.TrimStart().StartsWith("lobby_mode", StringComparison.Ordinal)
                                            && line.TrimStart()["lobby_mode".Length..].TrimStart().StartsWith('='));
        if (index >= 0)
        {
            lines[index] = setting;
        }
        else
        {
            lines.Add("# Written by the Reimagined launcher for a local Reimagined Loader test; put back when it ends.");
            lines.Add(setting);
        }
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    /// <summary>Ends the given processes and their children; ones already gone are fine.</summary>
    public static void Stop(IEnumerable<int> processIds)
    {
        foreach (var id in processIds)
        {
            try
            {
                using var process = Process.GetProcessById(id);
                process.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
                                                  or System.ComponentModel.Win32Exception or AggregateException)
            {
            }
        }
    }
}
