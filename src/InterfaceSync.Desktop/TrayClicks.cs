namespace InterfaceSync.Desktop;

internal enum TrayClickResult { OpenPanel, ClosePanel, OpenWindow }

/// <summary>
/// One click on the tray icon opens (or closes) the panel at once; a second one within the double-click time opens the
/// window. The system reports a double-click as two clicks, which used to open the panel and close it again.
/// </summary>
internal sealed class TrayClicks(TimeSpan doubleClickTime)
{
    /// <summary>Pressing the icon takes the focus from an open panel, which hides it just before the click is reported.</summary>
    internal static readonly TimeSpan SameClick = TimeSpan.FromMilliseconds(400);

    private DateTime? _last;

    public TrayClickResult Click(DateTime now, bool panelVisible, DateTime? panelHidden)
    {
        if (_last is { } last && now - last <= doubleClickTime)
        {
            _last = null;
            return TrayClickResult.OpenWindow;
        }
        _last = now;
        return panelVisible || (panelHidden is { } hidden && now - hidden <= SameClick) ? TrayClickResult.ClosePanel : TrayClickResult.OpenPanel;
    }
}
