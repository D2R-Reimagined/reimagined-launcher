using ReimaginedLauncher.Utilities;
using Xunit;

namespace ReimaginedLauncher.Tests;

public sealed class LauncherInstanceTests
{
    [Fact]
    public void SecondLaunchActivatesOwnerAndDoesNotReleaseItsLock()
    {
        var identity = Guid.NewGuid().ToString();
        using var owner = new LauncherInstance(identity);
        Assert.True(owner.IsPrimary);
        var activations = 0;
        owner.SetActivationHandler(() => Interlocked.Increment(ref activations));
        NotifyFromOtherThread(identity);
        NotifyFromOtherThread(identity);
        Assert.Equal(2, activations);
    }

    [Fact]
    public void ActivationDuringStartupIsDeliveredWhenWindowIsReady()
    {
        var identity = Guid.NewGuid().ToString();
        using var owner = new LauncherInstance(identity);
        NotifyFromOtherThread(identity);
        var activated = false;
        owner.SetActivationHandler(() => activated = true);
        Assert.True(activated);
    }

    [Fact]
    public void ExitReleasesOwnershipForNextLaunch()
    {
        var identity = Guid.NewGuid().ToString();
        using (var first = new LauncherInstance(identity)) Assert.True(first.IsPrimary);
        using var next = new LauncherInstance(identity);
        Assert.True(next.IsPrimary);
    }

    [Fact]
    public void DifferentPreviewIdentityCanRunIndependently()
    {
        using var release = new LauncherInstance(Guid.NewGuid() + "release");
        using var preview = new LauncherInstance(Guid.NewGuid() + "preview");
        Assert.True(release.IsPrimary);
        Assert.True(preview.IsPrimary);
    }

    [Fact]
    public void LocalRigActionReachesTheOwnerWithoutActivatingIt()
    {
        var identity = Guid.NewGuid().ToString();
        using var owner = new LauncherInstance(identity);
        var activations = 0;
        owner.SetActivationHandler(() => Interlocked.Increment(ref activations));
        Assert.Contains("still starting", SendLocalRigAction(identity, LocalRigAction.Status));

        var received = new List<LocalRigAction>();
        owner.SetLocalRigHandler(action =>
        {
            received.Add(action);
            return Task.FromResult(new LocalRigReport("running", "Läuft").ToJson());
        });
        Assert.Equal(new LocalRigReport("running", "Läuft").ToJson(), SendLocalRigAction(identity, LocalRigAction.Start));
        SendLocalRigAction(identity, LocalRigAction.Stop);
        Assert.Equal([LocalRigAction.Start, LocalRigAction.Stop], received);
        Assert.Equal(0, activations);
        NotifyFromOtherThread(identity);
        Assert.Equal(1, activations);
    }

    [Fact]
    public void FailingLocalRigHandlerAnswersFailedAndKeepsListening()
    {
        var identity = Guid.NewGuid().ToString();
        using var owner = new LauncherInstance(identity);
        owner.SetLocalRigHandler(_ => throw new AggregateException("not stopped"));
        Assert.Contains("\"failed\"", SendLocalRigAction(identity, LocalRigAction.Stop));

        owner.SetLocalRigHandler(_ => Task.FromResult(new LocalRigReport("idle", "").ToJson()));
        Assert.Contains("\"idle\"", SendLocalRigAction(identity, LocalRigAction.Status));
    }

    [Fact]
    public async Task LocalRigActionWithoutALauncherAnswersNothing()
        => Assert.Null(await LauncherInstance.SendLocalRigActionAsync(
            Guid.NewGuid().ToString(), LocalRigAction.Start, TimeSpan.FromMilliseconds(300)));

    [Theory]
    [InlineData(true, true, "Starting the local d2rds (its console opens)...", "starting")]
    [InlineData(true, false, "Running on Test ladder", "running")]
    [InlineData(false, false, "Failed: no server", "failed")]
    [InlineData(false, false, "Local test ended; the server was stopped.", "idle")]
    [InlineData(false, false, null, "idle")]
    public void LocalRigReportNamesTheState(bool busy, bool launching, string? status, string expected)
        => Assert.Equal(expected, LocalRigReport.From(busy, launching, status).State);

    // Blocks: the owner's mutex must be released on the thread that took it.
    private static string? SendLocalRigAction(string identity, LocalRigAction action)
        => LauncherInstance.SendLocalRigActionAsync(identity, action, TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();

    private static void NotifyFromOtherThread(string identity)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var second = new LauncherInstance(identity);
                Assert.False(second.IsPrimary);
                Assert.True(second.ActivateExistingAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult());
            }
            catch (Exception exception) { failure = exception; }
        });
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
        if (failure is not null) throw failure;
    }
}
