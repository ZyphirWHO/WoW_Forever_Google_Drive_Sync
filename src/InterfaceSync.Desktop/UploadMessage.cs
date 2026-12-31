using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using InterfaceSync.Core;
using InterfaceSync.Core.Localization;
using InterfaceSync.Core.Service;
using InterfaceSync.Core.Sync;

namespace InterfaceSync.Desktop;

/// <summary>
/// "Don't shut down or restart yet": shown when the game closes, on top but without taking the focus, until its settings
/// are copied and the cloud app had time to send them. Cloud apps don't tell other programs when they're done, so the
/// last step says where to look rather than promising it.
/// </summary>
internal sealed class UploadMessage : Window
{
    internal static readonly TimeSpan DoneShownFor = TimeSpan.FromSeconds(7);

    private readonly IAppHost _host;
    private readonly ContentControl _icon = new() { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 16, 0) };
    private readonly TextBlock _heading = Ui.Text("", 16, FontWeight.SemiBold);
    private readonly TextBlock _text = Ui.Text("", 13);
    private readonly ProgressBar _progress = new() { Height = 4, MinHeight = 4, IsIndeterminate = true, Margin = new Thickness(0, 14, 0, 0) };
    private readonly Button _open, _close;
    private AfterGameStage? _shown;
    private DispatcherTimer? _closing;

    public UploadMessage(IAppHost host)
    {
        _host = host;
        Title = ProductInfo.Name;
        Icon = AppIcons.App;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        Topmost = true;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { _icon, new StackPanel { Spacing = 6, Children = { _heading, _text } } } };
        Grid.SetColumn(row.Children[1], 1);
        _open = Ui.Button(L.F("Open {0}", host.Service.ProviderName), () => Actions.OpenCloudApp(_host), ButtonKind.Primary);
        _close = Ui.Button(L.T("Hide"), Close);
        Content = new StackPanel { Margin = new Thickness(22, 20, 22, 16), Children =
        {
            row, _progress,
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Children = { _close, _open } },
        } };
        Closed += (_, _) => _closing?.Stop();
        Refresh();
    }

    public void Refresh()
    {
        var service = _host.Service;
        var stage = service.AfterGame;
        bool playing = service.Workers.Any(w => w.Status == SyncStatus.GameRunning);
        if (stage == _shown && !(stage == AfterGameStage.None && playing)) return;
        if (stage == AfterGameStage.None && (_shown != AfterGameStage.Sending || playing))
        {
            // Playing again, nothing had changed, or something else needs the player (which has its own message).
            Dispatcher.UIThread.Post(Close);
            return;
        }
        _shown = stage;
        var cloud = service.ProviderName;
        (_heading.Text, _text.Text) = stage switch
        {
            AfterGameStage.Copying => (L.T("Don't shut down or restart yet"), L.T("Your WoW settings are being saved to the cloud.")),
            AfterGameStage.Sending => (L.T("Don't shut down or restart yet"), L.F("{0} is sending your WoW settings. This usually takes less than a minute.", cloud)),
            AfterGameStage.CloudAppClosed => (L.T("Your settings aren't uploaded yet"),
                L.F("{0} isn't running. Open it, and your settings upload by themselves a few minutes later.", cloud)),
            _ => (L.T("You can shut down now"), L.F("{0} has had time to send your settings. If your internet is slow, check that its icon says it's finished first.", cloud)),
        };
        bool done = stage == AfterGameStage.None;
        _icon.Content = done ? Ui.Icon(Ui.Cloud, 28, "InterfaceSyncGood") : Ui.Icon(Ui.Warning, 28, "InterfaceSyncWarning");
        _progress.IsVisible = stage is AfterGameStage.Copying or AfterGameStage.Sending;
        _close.Content = done ? L.T("Close") : L.T("Hide");
        _open.IsVisible = stage == AfterGameStage.CloudAppClosed;
        _closing?.Stop();
        if (!done) return;
        _closing = new DispatcherTimer { Interval = DoneShownFor };
        _closing.Tick += (_, _) => Close();
        _closing.Start();
    }

    /// <summary>For tests.</summary>
    internal string Heading => _heading.Text ?? "";
    internal string CloseLabel => _close.Content as string ?? "";
    internal string Message => _text.Text ?? "";
}
