#if DEBUG
using System.Threading.Tasks;
using Avalonia.Threading;
using ReimaginedLauncher.Utilities;
using ReimaginedLauncher.Views.Launch;

namespace ReimaginedLauncher;

public partial class MainWindow
{
    internal Task<string> HandleLocalRigActionAsync(LocalRigAction action)
        => Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var view = ContentArea.Content as LaunchView ?? LaunchView.LocalRigOwner;
            if (view is null && action != LocalRigAction.Start)
                return LocalRigReport.From(busy: false, launching: false, status: null).ToJson();
            view ??= new LaunchView();
            if (action == LocalRigAction.Start && view.CanStartLocalRig)
            {
                if (!NavigationList.IsEnabled)
                    return LocalRigReport.Blocked("Wait for the launcher to finish its current operation.").ToJson();
                if (ContentArea.Content is not LaunchView)
                {
                    await NavigateToLaunchViewAsync();
                    view = ContentArea.Content as LaunchView ?? view;
                }
            }
            return view.RunLocalRigAction(action).ToJson();
        });
}
#endif
