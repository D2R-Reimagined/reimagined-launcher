using System.IO.Compression;
using ReimaginedLauncher.Utilities;
using Xunit;

namespace ReimaginedLauncher.Tests;

public sealed class CrashReportServiceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly DateTime _now = DateTime.UtcNow;

    private string Write(string name, string content, int minutes = 0)
    {
        var path = Path.Combine(_root.FullName, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, _now.AddMinutes(minutes));
        return path;
    }

    private string Dump(int pid, int minutes = 0) =>
        Write($"reimagined-crash-{pid}.dmp", "MDMP" + new string('x', 64), minutes);

    [Fact]
    public void LatestUsesModeAndTimeAndSkipsEmptyAndUnrelatedFiles()
    {
        Dump(21, -8);
        Write("mods/ReimaginedLadder/rl/logs/reimagined-runtime-21.log", "ladder", -8);
        Dump(12, -2);
        Write("mods/Reimagined/d2rloader/logs/reimagined-runtime-12.log", "normal", -2);
        Write("reimagined-crash-42.dmp", "");
        Write("reimagined-crash-unrelated.dmp", new string('x', 64));
        Assert.Equal(21u, CrashReportService.Latest(_root.FullName, LaunchExperience.Ladder)!.ProcessId);
        Assert.Equal(12u, CrashReportService.Latest(_root.FullName, LaunchExperience.Offline)!.ProcessId);
        Assert.Equal(new uint[] { 12, 21 }, CrashReportService.Find(_root.FullName).Select(c => c.ProcessId));
    }

    [Fact]
    public void ExportIncludesOnlyMatchingFilesAndOmitsSensitiveLogLines()
    {
        var dump = Dump(42);
        Write("reimagined-core-42.log", "trace\nAuthorization: Bearer SECRET");
        Write("mods/ReimaginedLadder/rl/logs/reimagined-runtime-42.log", "fault\naccess_token = SECRET\nladder_launch_ticket=SECRET");
        Write("mods/ReimaginedLadder/rl/logs/chat.log", "private");
        Write("reimagined-core-142.log", "other");
        Write("reimagined-secrets/session.toml", "private");
        var crash = Assert.Single(CrashReportService.Find(_root.FullName));
        var path = CrashReportService.Export(crash, _root.FullName);
        Assert.NotEqual(path, CrashReportService.Export(crash, _root.FullName));
        using var zip = ZipFile.OpenRead(path);
        Assert.Equal(4, zip.Entries.Count);
        Assert.Equal(File.ReadAllText(dump), Read(zip, Path.GetFileName(dump)));
        Assert.Contains("Mode: Ladder", Read(zip, "report.txt"));
        Assert.Contains("trace", Read(zip, "reimagined-core-42.log"));
        Assert.Contains("fault", Read(zip, "reimagined-runtime-42.log"));
        Assert.All(zip.Entries, entry => Assert.DoesNotContain("SECRET", Read(zip, entry.Name)));
    }

    [Fact]
    public void DumpOnlyExcludesReusedPidLogsAndReportsMissingFiles()
    {
        Dump(42);
        Write("reimagined-core-42.log", "new launch", 10);
        Write("mods/ReimaginedLadder/rl/logs/reimagined-runtime-42.log", "stale", -1440);
        var crash = Assert.Single(CrashReportService.Find(_root.FullName));
        Assert.Null(crash.IsLadder);
        using var zip = ZipFile.OpenRead(CrashReportService.Export(crash, _root.FullName));
        Assert.Equal(2, zip.Entries.Count);
        Assert.Contains("Runtime: unavailable", Read(zip, "report.txt"));
    }

    [Fact]
    public void ChangedDumpLeavesNoPartialArchive()
    {
        var path = Dump(42);
        var crash = Assert.Single(CrashReportService.Find(_root.FullName));
        File.AppendAllText(path, "changed");
        Assert.Throws<IOException>(() => CrashReportService.Export(crash, _root.FullName));
        Assert.Single(_root.GetFiles());
    }

    private static string Read(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    public void Dispose() => _root.Delete(true);
}
