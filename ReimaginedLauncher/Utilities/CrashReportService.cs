using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;

namespace ReimaginedLauncher.Utilities;

internal sealed record LoaderCrash(FileInfo Dump, uint ProcessId, DateTime TimeUtc, FileInfo? Core,
    FileInfo? Runtime, bool? IsLadder)
{
    public string Mode => IsLadder switch { true => "Ladder", false => "Non-ladder", null => "Unknown mode" };
    public string Description => $"{TimeUtc.ToLocalTime():g} · {Mode} · PID {ProcessId}";
}

internal static class CrashReportService
{
    private const string Prefix = "reimagined-crash-";

    internal static IEnumerable<LoaderCrash> Find(string? installDirectory)
    {
        var root = InstallDirectoryValidator.NormalizeInstallDirectory(installDirectory);
        if (!Directory.Exists(root))
            yield break;

        var dumps = new DirectoryInfo(root).EnumerateFiles($"{Prefix}*.dmp").OrderByDescending(f => f.LastWriteTimeUtc);
        foreach (var dump in dumps)
        {
            if (dump.Attributes.HasFlag(FileAttributes.ReparsePoint) || dump.Length < 32
                || !dump.Name.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase)
                || !uint.TryParse(dump.Name.AsSpan(Prefix.Length, dump.Name.Length - Prefix.Length - 4),
                    NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid == 0)
                continue;

            var time = dump.LastWriteTimeUtc;
            var core = MatchingLog(Path.Combine(root, $"reimagined-core-{pid}.log"), time);
            var name = $"reimagined-runtime-{pid}.log";
            var runtime = new[] { ModInstallationPaths.LadderModName, ModInstallationPaths.NormalModName }
                .SelectMany(mod => new[] { "rl", "d2rloader" }.Select(loader =>
                    (Mod: mod, File: MatchingLog(Path.Combine(root, "mods", mod, loader, "logs", name), time))))
                .Where(candidate => candidate.File != null)
                .OrderBy(candidate => (candidate.File!.LastWriteTimeUtc - time).Duration())
                .FirstOrDefault();
            yield return new LoaderCrash(dump, pid, time, core, runtime.File,
                runtime.File == null ? null : runtime.Mod == ModInstallationPaths.LadderModName);
        }
    }

    internal static LoaderCrash? Latest(string? installDirectory, LaunchExperience experience) =>
        Find(installDirectory).FirstOrDefault(crash => crash.IsLadder == null
            || crash.IsLadder == (experience == LaunchExperience.Ladder));

    private static FileInfo? MatchingLog(string path, DateTime time)
    {
        // Windows reuses process IDs. Discard stale logs and logs from subsequent launches.
        var file = new FileInfo(path);
        return file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.Length > 0
            && (file.LastWriteTimeUtc - time).TotalMinutes is >= -30 and <= 1 ? file : null;
    }

    internal static string Export(LoaderCrash crash, string destination)
    {
        Directory.CreateDirectory(destination);
        var stem = $"Reimagined-{crash.TimeUtc:yyyyMMdd-HHmmss}Z-{crash.ProcessId}";
        var path = Path.Combine(destination, $"{stem}-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                using (var dump = OpenSnapshot(crash.Dump))
                {
                    Span<byte> signature = stackalloc byte[4];
                    dump.ReadExactly(signature);
                    if (!signature.SequenceEqual("MDMP"u8))
                        throw new InvalidDataException("The selected file is not a Windows minidump.");
                    dump.Position = 0;
                    using var entry = zip.CreateEntry(crash.Dump.Name).Open();
                    dump.CopyTo(entry);
                }

                foreach (var file in new[] { crash.Core, crash.Runtime })
                {
                    if (file == null) continue;
                    using var reader = new StreamReader(OpenSnapshot(file));
                    using var writer = new StreamWriter(zip.CreateEntry(file.Name).Open());
                    while (reader.ReadLine() is { } line)
                        writer.WriteLine(SensitiveLine.IsMatch(line) ? "[sensitive line omitted]" : line);
                }

                using var summary = new StreamWriter(zip.CreateEntry("report.txt").Open());
                summary.WriteLine($"Reimagined Loader crash (UTC): {crash.TimeUtc:O}");
                summary.WriteLine($"Process ID: {crash.ProcessId}");
                summary.WriteLine($"Mode: {crash.Mode}");
                summary.WriteLine($"Core: {crash.Core?.Name ?? "unavailable"}");
                summary.WriteLine($"Runtime: {crash.Runtime?.Name ?? "unavailable"}");
                summary.WriteLine($"Exported with launcher {typeof(CrashReportService).Assembly.GetName().Version}");
            }

            var target = Path.Combine(destination, stem + ".zip");
            for (var i = 2; File.Exists(target); i++)
                target = Path.Combine(destination, $"{stem} ({i}).zip");
            File.Move(path, target);
            return target;
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static readonly Regex SensitiveLine = new(
        @"authorization|bearer\s|(?:token|ticket|password|session_id|server_key)[""']?\s*[:=]|-token\s",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static FileStream OpenSnapshot(FileInfo file)
    {
        var stream = File.Open(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (File.GetLastWriteTimeUtc(stream.SafeFileHandle) != file.LastWriteTimeUtc || stream.Length != file.Length)
                throw new IOException("The crash files changed. Refresh the crash list and try again.");
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }
}
