#if DEBUG
using System;
using System.Text.Json;

namespace ReimaginedLauncher.Utilities;

/// <summary>Values are the bytes sent over the launcher's pipe, where 1 is "activate".</summary>
internal enum LocalRigAction : byte
{
    Status = 2,
    Start = 3,
    Stop = 4
}

internal sealed record LocalRigReport(string State, string Message)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    internal static LocalRigReport Blocked(string message) => new("blocked", message);

    internal static LocalRigReport From(bool busy, bool launching, string? status) => new(
        (busy, launching) switch
        {
            (true, true) => "starting",
            (true, false) => "running",
            _ => status?.StartsWith("Failed: ", StringComparison.Ordinal) == true ? "failed" : "idle"
        },
        status ?? string.Empty);

    internal string ToJson() => JsonSerializer.Serialize(this, Options);
}

/// <summary>
/// Debug builds only: <c>ReimaginedLauncher.exe --local-rig status|start|stop</c> asks the launcher
/// that is already open and prints a <see cref="LocalRigReport"/>. Start returns at once; poll status.
/// The launcher is a Windows GUI app: redirect or pipe its output and wait for the process to read the report and exit code.
/// </summary>
internal static class LocalRigCommand
{
    internal const string Argument = "--local-rig";

    internal static int Run(string[] args)
    {
        if (args.Length != 2 || !Enum.TryParse<LocalRigAction>(args[1], ignoreCase: true, out var action) || !Enum.IsDefined(action))
        {
            Console.Error.WriteLine($"Usage: {Argument} status|start|stop");
            return 2;
        }
        var answer = LauncherInstance.SendLocalRigActionAsync(LauncherInstance.DefaultIdentity, action, TimeSpan.FromSeconds(5))
            .GetAwaiter().GetResult();
        if (answer is null)
        {
            Console.Error.WriteLine("No open Debug launcher answered.");
            return 1;
        }
        Console.WriteLine(answer);
        return 0;
    }
}
#endif
