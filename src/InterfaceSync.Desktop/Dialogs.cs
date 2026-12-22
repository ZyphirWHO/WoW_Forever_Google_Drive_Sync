using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using InterfaceSync.Core;
using InterfaceSync.Core.Localization;
using InterfaceSync.Core.Sync;

namespace InterfaceSync.Desktop;

/// <summary>Small windows: messages, About, and the "which settings do you keep?" choice.</summary>
internal static class Dialogs
{
    internal static TextBlock Text(string text, double size = 13, FontWeight weight = FontWeight.Normal) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, FontSize = size, FontWeight = weight, Margin = new Thickness(0, 0, 0, 8),
    };

    internal static Button Button(string label, Action onClick, bool isDefault = false)
    {
        var b = new Button { Content = label, IsDefault = isDefault, Margin = new Thickness(6, 0, 0, 0) };
        b.Click += (_, _) => onClick();
        return b;
    }

    internal static StackPanel Buttons(params Button[] buttons)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        foreach (var b in buttons) panel.Children.Add(b);
        return panel;
    }

    private static Window Small(string title, Control content, double width = 480) => new()
    {
        Title = title,
        Icon = AppIcons.App,
        Width = width,
        SizeToContent = SizeToContent.Height,
        CanResize = false,
        WindowStartupLocation = WindowStartupLocation.CenterScreen,
        Content = content,
    };

    /// <summary>A message in the app's look: an icon, an optional heading, the text and an OK button.</summary>
    public static Window Message(string message, string? heading = null, bool warning = false)
    {
        Window? w = null;
        var icon = Ui.Icon(warning ? Ui.Warning : Ui.Info, 26, warning ? "InterfaceSyncWarning" : "InterfaceSyncAccent");
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new Thickness(0, 2, 16, 0);
        var text = new StackPanel { Spacing = 6 };
        if (heading != null) text.Children.Add(Ui.Text(heading, 15, FontWeight.SemiBold));
        text.Children.Add(Ui.Text(message, 13));
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { icon, text } };
        Grid.SetColumn(text, 1);
        var ok = Ui.Button(L.T("OK"), () => w!.Close(), ButtonKind.Primary);
        ok.IsDefault = true;
        var root = new StackPanel { Margin = new Thickness(22, 20, 22, 16), Children =
        {
            row,
            new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Children = { ok } },
        } };
        return w = Small(ProductInfo.Name, root);
    }

    /// <summary>
    /// "A new version is available" as a small window, for a Mac (which can't show notifications from an unsigned app):
    /// Download update, Skip this version, or Later.
    /// </summary>
    public static Window UpdateAvailable(string heading, string detail, Action download, Action skip, Action whatsNew)
    {
        Window? w = null;
        var icon = Ui.Icon(Ui.Download, 26, "InterfaceSyncAccent");
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new Thickness(0, 2, 16, 0);
        var text = new StackPanel { Spacing = 6, Children = { Ui.Text(heading, 15, FontWeight.SemiBold), Ui.Text(detail, 13) } };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { icon, text } };
        Grid.SetColumn(text, 1);
        var get = Ui.Button(L.T("Download update"), () => { w!.Close(); download(); }, ButtonKind.Primary, Ui.Download);
        get.IsDefault = true;
        var later = Ui.Button(L.T("Later"), () => w!.Close());
        later.IsCancel = true;
        var skipButton = Ui.Button(L.T("Skip this version"), () => { w!.Close(); skip(); }, ButtonKind.Ghost);
        var notes = Ui.Button(L.T("What's new"), whatsNew, ButtonKind.Ghost);
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { notes, skipButton } };
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { later, get } };
        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(0, 16, 0, 0), Children = { left, right } };
        Grid.SetColumn(right, 1);
        var root = new StackPanel { Margin = new Thickness(22, 20, 22, 16), Children = { row, buttons } };
        return w = Small(ProductInfo.Name, root, 560);
    }

    internal static string AboutText =>
        $"{ProductInfo.Tagline}\n\n{ProductInfo.NotAffiliated}\n\n{ProductInfo.TrademarkNotice}\n\nVersion {ProductInfo.DisplayVersion}. {ProductInfo.Licence}.\n\n{ProductInfo.FontCredit}";

    public static Window About()
    {
        Window? w = null;
        var (banner, _) = Brand.Banner(L.F("Version {0}", ProductInfo.DisplayVersion));
        var ok = Ui.Button(L.T("OK"), () => w!.Close(), ButtonKind.Primary);
        ok.IsDefault = true;
        var root = new StackPanel { Children =
        {
            banner,
            new StackPanel { Margin = new Thickness(22, 16, 22, 16), Children =
            {
                Ui.Text(AboutText, 12.5),
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0), Children = { ok } },
            } },
        } };
        return w = Small(L.F("About {0}", ProductInfo.Name), root, 560);
    }

    /// <summary>
    /// "Settings changed in two places": this computer's copy and the cloud copy side by side (which computer, when each
    /// last changed, the newer one marked), each with its Keep button. Calls back with null on "Decide later".
    /// </summary>
    public static Window ChooseKeep(string version, ConflictInfo c, Action<KeepChoice?> answer)
    {
        Window? w = null;
        bool answered = false;
        void Done(KeepChoice? k) { answered = true; answer(k); w!.Close(); }

        Border Side(string icon, string title, DateTime? changed, bool newer, string keep, KeepChoice choice, string effect)
        {
            var button = Ui.Button(keep, () => Done(choice), newer ? ButtonKind.Primary : ButtonKind.Secondary);
            if (newer) button.IsDefault = true;
            var stack = new StackPanel { Spacing = 6, Children =
            {
                Ui.Icon(icon, 24),
                Ui.Text(title, 14, FontWeight.SemiBold),
            } };
            ((Control)stack.Children[0]).HorizontalAlignment = HorizontalAlignment.Left;
            if (newer) stack.Children.Add(Ui.Pill(c.MissedOurs ? L.T("Recommended") : L.T("Newer"), "InterfaceSyncAccent"));
            ((Control)stack.Children[^1]).HorizontalAlignment = HorizontalAlignment.Left;
            stack.Children.Add(Ui.Text(changed is { } t
                ? L.F("Last changed {0} ({1})", t.ToLocalTime().ToString("ddd d MMM, HH:mm", L.Culture), StatusWords.Ago(t, DateTime.UtcNow))
                : L.T("Last changed: unknown"), 12.5));
            stack.Children.Add(Ui.Text(effect, 12, brush: "InterfaceSyncMuted", bottom: 6));
            stack.Children.Add(button);
            var card = Ui.CardOf(stack);
            if (newer) { Ui.Res(card, Border.BorderBrushProperty, "InterfaceSyncAccent"); card.BorderThickness = new Thickness(1.5); }
            return card;
        }

        bool mac = Os.IsMac;
        var here = mac
            ? (c.LocalMachine != null ? L.F("This Mac ({0})", c.LocalMachine) : L.T("This Mac"))
            : (c.LocalMachine != null ? L.F("This PC ({0})", c.LocalMachine) : L.T("This PC"));
        var mine = Side(Ui.Game, here, c.LocalNewestUtc, c.Suggested == KeepChoice.Local,
            mac ? L.T("Keep this Mac's settings") : L.T("Keep this PC's settings"), KeepChoice.Local,
            mac ? L.T("Uses the settings on this Mac and uploads them, replacing the cloud copy.")
                : L.T("Uses the settings on this PC and uploads them, replacing the cloud copy."));
        var cloud = Side(Ui.Cloud, c.CloudPushedBy != null ? L.F("Cloud copy (from {0})", c.CloudPushedBy) : L.T("Cloud copy"), c.CloudNewestUtc, c.Suggested == KeepChoice.Cloud,
            c.Mixed ? L.F("Use {0}'s changes", Other(c)) : L.T("Keep the cloud settings"), KeepChoice.Cloud,
            c.Mixed ? (mac ? L.F("Takes the files {0} changed, keeps the rest of this Mac's, and uploads the result.", Other(c))
                           : L.F("Takes the files {0} changed, keeps the rest of this PC's, and uploads the result.", Other(c))) :
            mac ? L.T("Downloads the cloud copy, replacing this Mac's settings.") : L.T("Downloads the cloud copy, replacing this PC's settings."));
        mine.Margin = new Thickness(0, 0, 8, 0);
        cloud.Margin = new Thickness(8, 0, 0, 0);
        var sides = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Children = { mine, cloud } };
        Grid.SetColumn(cloud, 1);

        var later = Ui.Button(L.T("Decide later"), () => Done(null), ButtonKind.Ghost);
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 12, 0, 0), Children =
        {
            Ui.Text(L.T("The copy you don't keep is saved as a backup, so you can get it back any time from Backups."), 12, brush: "InterfaceSyncMuted"),
            later,
        } };
        Grid.SetColumn(later, 1);
        var root = new StackPanel { Margin = new Thickness(22, 20, 22, 16), Spacing = 4, Children =
        {
            Ui.Text(L.F("{0}: settings changed in two places", version), 19, FontWeight.SemiBold),
            Ui.Text(ConflictReason(c), 12.5, brush: "InterfaceSyncMuted", bottom: 10),
            sides,
            footer,
        } };
        w = Small(L.F("{0}: choose which settings to keep", ProductInfo.Name), root, 760);
        w.Closed += (_, _) => { if (!answered) answer(null); };
        return w;
    }

    /// <summary>
    /// Why the settings clash, in the player's language and for this kind of computer. The engine keeps its reason
    /// in English (it also goes to the log), so the kind of clash is recognised from it.
    /// </summary>
    internal static string ConflictReason(ConflictInfo c)
    {
        bool mac = Os.IsMac;
        if (c.Mixed)
            return mac ? L.F("{0} uploaded before it had this Mac's latest settings, so the cloud now holds a mix of both.", Other(c))
                       : L.F("{0} uploaded before it had this PC's latest settings, so the cloud now holds a mix of both.", Other(c));
        if (c.MissedOurs)
            return mac ? L.F("{0} uploaded before it had this Mac's latest settings.", Other(c))
                       : L.F("{0} uploaded before it had this PC's latest settings.", Other(c));
        if (c.Reason.StartsWith("First sync on this PC", StringComparison.Ordinal))
            return mac ? L.T("This Mac's settings are newer than the cloud copy, and this is its first sync. If your cloud app on this Mac isn't fully synced yet, the cloud copy shown here may be out of date.")
                       : L.T("This PC's settings are newer than the cloud copy, and this is its first sync. If your cloud app on this PC isn't fully synced yet, the cloud copy shown here may be out of date.");
        if (c.Reason.StartsWith("The cloud copy changed", StringComparison.Ordinal))
            return mac ? L.T("The cloud copy changed, but it isn't clearly newer than this Mac's settings.")
                       : L.T("The cloud copy changed, but it isn't clearly newer than this PC's settings.");
        return mac ? L.T("Settings changed on this Mac and on another computer since the last sync.")
                   : L.T("Settings changed on this PC and on another computer since the last sync.");
    }

    private static string Other(ConflictInfo c) => c.CloudPushedBy is { Length: > 0 } by ? by : L.T("Another computer");

    internal static string Format(DateTime? utc) => utc?.ToLocalTime().ToString("g") ?? "never";
}
