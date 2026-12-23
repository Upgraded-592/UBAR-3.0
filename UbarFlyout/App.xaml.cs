using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace UbarFlyout;

public partial class App : Application
{
    private MainWindow? _window;
    private FlyoutPipeServer? _pipeServer;
    private DispatcherQueue? _uiQueue;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Keep the host process and window alive, but keep the window hidden while idle.
        _window = new MainWindow();
        _uiQueue = DispatcherQueue.GetForCurrentThread();

        _pipeServer = new FlyoutPipeServer();
        _pipeServer.CommandReceived += HandlePipeCommand;
        _pipeServer.Start();
    }

    private void HandlePipeCommand(FlyoutCommand command)
    {
        bool queued = _uiQueue?.TryEnqueue(() => HandleCommandOnUiThread(command)) ?? false;
        if (!queued)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Could not dispatch flyout command: {command.Action} / {command.FlyoutId}");
        }
    }


    private void HandleCommandOnUiThread(FlyoutCommand command)
    {
        if (_window is null)
            return;

        switch (command.Action.Trim().ToLowerInvariant())
        {
            case "hide":
            case "close":
                _window.HideFlyout();
                break;

            case "show":
            case "open":
                _window.ShowFlyout(
                    command.ScreenX,
                    command.ScreenY,
                    flyoutId: command.FlyoutId
                );
                break;

            default:
                System.Diagnostics.Debug.WriteLine(
                    $"Ignored unsupported flyout action: {command.Action} ({command.FlyoutId})");
                break;
        }
    }
}
