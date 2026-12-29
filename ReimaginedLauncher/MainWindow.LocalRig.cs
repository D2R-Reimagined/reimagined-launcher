#if DEBUG
using System.Threading.Tasks;
using Avalonia.Threading;
using ReimaginedLauncher.Utilities;
using ReimaginedLauncher.Views.Launch;

namespace ReimaginedLauncher;

public partial class MainWindow
{
    internal async Task<string> HandleLocalRigActionAsync(LocalRigAction action)
    {
        if (action == LocalRigAction.Start)
        {
            var onLaunchPage = await Dispatcher.UIThread.InvokeAsync(() => ContentArea.Content is LaunchView);
            if (!onLaunchPage) await NavigateToLaunchViewAsync();
        }
        return await Dispatcher.UIThread.InvokeAsync(() =>
            (ContentArea.Content as LaunchView ?? new LaunchView()).RunLocalRigAction(action).ToJson());
    }
}
#endif
