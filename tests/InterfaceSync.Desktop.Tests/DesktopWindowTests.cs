using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using InterfaceSync.Core.Abstractions;
using InterfaceSync.Core.Logging;
using InterfaceSync.Core.Platform;
using InterfaceSync.Core.Service;
using InterfaceSync.Core.Settings;
using InterfaceSync.Core.Tests.Fakes;
using InterfaceSync.Desktop;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(InterfaceSync.Desktop.Tests.TestAppBuilder))]

namespace InterfaceSync.Desktop.Tests;

public sealed class TestApp : Application
{
    public override void Initialize()
    {
        Styles.Add(Look.Create());
        Look.AddResources(Resources);
    }
}

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<TestApp>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });   // real text rendering, so the embedded font is exercised
}

/// <summary>Runs the Mac windows headless (on any OS) against a real SyncService over a Mac-shaped temp layout.</summary>
public sealed class DesktopWindowTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "is-mac-ui", Guid.NewGuid().ToString("N"));

    private readonly FakeProcessList _processes = new();
    private readonly FakeClock _clock = new(DateTime.UtcNow);

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private sealed class Host(SyncService service, InterfaceSync.Core.Updates.Updater? updater = null) : IAppHost
    {
        public SyncService Service { get; } = service;
        public InterfaceSync.Core.Updates.Updater? Updater => updater;
        public void Run(Action work, Action? afterOnUi = null) { work(); if (afterOnUi != null) Dispatcher.UIThread.Post(afterOnUi); }
    }

    private (SyncService service, string myDrive) MakeService(bool setupComplete)
    {
        var home = Path.Combine(_root, "Users", "player");
        var env = new FakeEnvironment
        {
            Os = HostOs.MacOS, UserProfile = home,
            LocalAppData = Path.Combine(home, "Library", "Application Support"),
            RoamingAppData = Path.Combine(home, "Library", "Application Support"),
            ProgramData = Path.Combine(_root, "Users", "Shared"),
        };
        var wow = Path.Combine(_root, "Applications", "World of Warcraft");
        Directory.CreateDirectory(Path.Combine(wow, "_retail_", "World of Warcraft.app", "Contents", "MacOS"));
        Directory.CreateDirectory(Path.Combine(wow, "_retail_", "WTF", "Account", "PLAYER#1"));
        File.WriteAllText(Path.Combine(wow, "_retail_", "WTF", "Account", "PLAYER#1", "macros-cache.txt"), "mac settings");
        var myDrive = Path.Combine(home, "Library", "CloudStorage", "GoogleDrive-someone@example.com", "My Drive");
        Directory.CreateDirectory(myDrive);

        var fs = new PhysicalFileSystem();
        var paths = new AppPaths(env.LocalAppData);
        var settings = new AppSettings { WowInstallOverride = wow, SetupComplete = setupComplete };
        if (setupComplete) settings.EnabledVersions["_retail_"] = true;
        new SettingsStore(fs, paths.Data).Save(settings);
        var service = new SyncService(fs, new NoRegistry(), _processes, env, _clock, new MemoryLog(), paths, "MacBook");
        service.Start();
        return (service, myDrive);
    }

    [AvaloniaFact]
    public void Setup_finds_the_mac_install_and_cloud_folder_then_runs_the_first_sync_to_finish()
    {
        var (service, myDrive) = MakeService(setupComplete: false);
        var window = new SetupWindow(new Host(service));
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(1, window.VersionCount);
        Assert.Equal(["Google Drive", $"OneDrive (not found on this {Os.Machine})", $"Dropbox (not found on this {Os.Machine})", $"iCloud Drive (not found on this {Os.Machine})"], window.ProviderChoices);
        Assert.True(window.CanStart);

        window.ClickStart();
        Dispatcher.UIThread.RunJobs();

        Assert.True(window.IsFinished);
        if (Os.IsMac) Assert.Contains("menu bar", window.Afterword);
        else
        {
            Assert.Contains("by the clock", window.Afterword);
            Assert.DoesNotContain("menu", window.Afterword);
            Assert.DoesNotContain("macOS", window.Afterword);
        }
        var result = Assert.Single(window.Results);
        Assert.StartsWith($"_retail_: Done. Google Drive had no settings for this version yet, so this {Os.Machine}'s were uploaded.", result);
        Assert.Equal("mac settings", File.ReadAllText(Path.Combine(myDrive, "InterfaceSync", "_retail_", "WTF-Account", "PLAYER#1", "macros-cache.txt")));
        window.Close();
        Assert.True(window.Started);
        Assert.True(service.Settings.SetupComplete);
    }

    [AvaloniaFact]
    public void Setup_offers_the_choice_when_the_cloud_already_has_settings_and_uses_it()
    {
        var (service, myDrive) = MakeService(setupComplete: false);
        var cloud = Path.Combine(myDrive, "InterfaceSync", "_retail_", "WTF-Account", "PLAYER#1");
        Directory.CreateDirectory(cloud);
        File.WriteAllText(Path.Combine(cloud, "macros-cache.txt"), "from the PC");
        File.SetLastWriteTimeUtc(Path.Combine(cloud, "macros-cache.txt"), DateTime.UtcNow.AddDays(-1));   // older than this Mac's
        service.Reload();
        var window = new SetupWindow(new Host(service));
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(["_retail_"], window.ChoiceVersions);
        Assert.Contains("Quit the game on one computer", SetupWindow.HowItWorks);
        window.ClickStart();
        Dispatcher.UIThread.RunJobs();

        Assert.True(window.IsFinished);
        Assert.Equal("mac settings", File.ReadAllText(Path.Combine(cloud, "macros-cache.txt")));    // newer one preselected: this Mac's
        window.Close();
    }

    [AvaloniaFact]
    public void Appearance_switches_to_the_soft_dark_palette_and_back_and_is_saved()
    {
        var (service, _) = MakeService(setupComplete: true);
        var host = new Host(service);
        var window = new MainWindow(host);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            DesktopApp.ChooseTheme(host, AppTheme.Dark);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Avalonia.Styling.ThemeVariant.Dark, Application.Current!.ActualThemeVariant);
            Assert.Equal(AppTheme.Dark, service.Settings.Theme);
            // The window background is the warm charcoal, not Fluent's near-black.
            Assert.True(Application.Current.TryGetResource("SystemRegionColor", Avalonia.Styling.ThemeVariant.Dark, out var region));
            Assert.Equal(Avalonia.Media.Color.Parse(InterfaceSync.Core.ThemePalette.Dark.Window), region);

            // Headings use the embedded Cinzel font, not a fallback.
            var heading = Avalonia.Media.FontManager.Current.TryGetGlyphTypeface(new Avalonia.Media.Typeface(Brand.Heading, weight: Avalonia.Media.FontWeight.Bold), out var face);
            Assert.True(heading);
            Assert.Equal("Cinzel", face!.FamilyName);

            DesktopApp.ChooseTheme(host, AppTheme.Light);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Avalonia.Styling.ThemeVariant.Light, Application.Current.ActualThemeVariant);
            Assert.Equal(AppTheme.Light, service.Settings.Theme);
        }
        finally { Look.Apply(AppTheme.System); window.AllowClose(); }
    }

    [AvaloniaFact]
    public void Setup_switches_on_open_at_login_by_default()
    {
        var (service, _) = MakeService(setupComplete: false);
        var home = Path.Combine(_root, "Users", "player");
        var app = "/Applications/Interface Sync.app/Contents/MacOS/InterfaceSync";
        var startup = new MacStartAtLogin(new PhysicalFileSystem(), home, app, "io.github.zyphirwho.interfacesync");
        var window = new SetupWindow(new Host(service), startup);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.True(window.StartAtLoginChecked);
        window.ClickStart();
        Dispatcher.UIThread.RunJobs();

        var plist = Path.Combine(home, "Library", "LaunchAgents", "io.github.zyphirwho.interfacesync.plist");
        Assert.True(File.Exists(plist));
        Assert.Contains($"<string>{app}</string>", File.ReadAllText(plist));
        Assert.True(startup.IsEnabled);
        window.Close();
    }

    [AvaloniaFact]
    public void Setup_is_a_wizard_that_walks_through_its_steps()
    {
        var (service, _) = MakeService(setupComplete: false);
        var window = new SetupWindow(new Host(service));
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Welcome", window.CurrentStep);
        window.ClickNext();
        Assert.Equal("Your setup", window.CurrentStep);
        window.ClickNext();
        Assert.Equal("Finish", window.CurrentStep);               // empty cloud: no "Your settings" step
        window.ClickNext();                                       // Start syncing
        Dispatcher.UIThread.RunJobs();
        Assert.True(window.IsFinished);
        Assert.Equal("Syncing", window.CurrentStep);
        window.Close();
    }

    private sealed class NewerRelease : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    { "tag_name": "v9.9.9", "html_url": "https://github.com/o/r/releases/tag/v9.9.9", "draft": false, "prerelease": false, "body": "",
                      "assets": [ { "name": "InterfaceSync-9.9.9-macos-arm64.dmg", "browser_download_url": "https://github.com/o/r/releases/download/v9.9.9/InterfaceSync-9.9.9-macos-arm64.dmg", "size": 1 } ] }
                    """),
            });
    }

    private InterfaceSync.Core.Updates.Updater NewerUpdater(SyncService service)
    {
        var u = new InterfaceSync.Core.Updates.Updater(service, new HttpClient(new NewerRelease()), new FakeClock(DateTime.UtcNow), "3.0.0");
        u.CheckAsync().GetAwaiter().GetResult();
        return u;
    }

    private string Account => Path.Combine(_root, "Applications", "World of Warcraft", "_retail_", "WTF", "Account", "PLAYER#1");

    private void WriteSetting(string relative, string text)
    {
        var path = Path.Combine(Account, relative.Replace('\\', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [AvaloniaFact]
    public void Main_window_opens_on_home_and_moves_between_every_page()
    {
        var (service, _) = MakeService(setupComplete: true);
        service.Poll();
        var window = new MainWindow(new Host(service));
        window.Show();
        window.Refresh();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Home", window.CurrentPage);
        var home = (HomePage)window.PageFor("Home");
        Assert.Equal("Everything is in sync", home.Headline);
        Assert.StartsWith("Last synced", home.Detail);
        Assert.Contains("_retail_: In sync", home.TileTexts);
        foreach (var page in MainWindow.PageKeys)
        {
            window.Navigate(page);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(page, window.CurrentPage);
        }
        window.AllowClose();
    }

    [AvaloniaFact]
    public void Messages_that_need_the_player_appear_above_every_page()
    {
        var (service, myDrive) = MakeService(setupComplete: true);
        Directory.CreateDirectory(Path.Combine(myDrive, "InterfaceSync (1)", "_retail_"));
        File.WriteAllText(Path.Combine(myDrive, "InterfaceSync (1)", "_retail_", "x.lua"), "x");
        service.Start();
        service.Poll();
        var window = new MainWindow(new Host(service, NewerUpdater(service)));
        window.Show();
        window.Refresh();
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(window.BarTitles, t => t == "Interface Sync 9.9.9 is available");
        Assert.Contains(window.BarTitles, t => t.Contains("made a copy"));
        window.Navigate("Activity");
        Assert.Contains(window.BarTitles, t => t == "Interface Sync 9.9.9 is available");
        window.ShowUpdated();
        Assert.Contains(window.BarTitles, t => t.StartsWith("Updated to version"));
        window.AllowClose();
    }

    [AvaloniaFact]
    public void Backups_page_saves_a_snapshot_restores_it_with_undo_and_deletes_it_with_undo()
    {
        var (service, _) = MakeService(setupComplete: true);
        service.Poll();
        var window = new MainWindow(new Host(service));
        window.Show();
        window.Navigate("Backups", "_retail_");
        Dispatcher.UIThread.RunJobs();
        var page = (BackupsPage)window.PageFor("Backups");

        var snap = page.SaveSnapshot("Raid night");
        Assert.NotNull(snap);
        Assert.Equal("Saved the snapshot \"Raid night\"", window.ToastText);
        Assert.Contains(page.Shown, b => b.Pinned);

        var macros = Path.Combine(Account, "macros-cache.txt");
        File.WriteAllText(macros, "changed later");
        page.Restore(snap!);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("mac settings", File.ReadAllText(macros));
        Assert.StartsWith("_retail_ is back as it was on", window.ToastText);
        window.ClickUndo();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("changed later", File.ReadAllText(macros));            // undone exactly
        Assert.Equal("Restore undone.", window.ToastText);

        var zip = Path.Combine(_root, "copy.zip");
        BackupsPage.SaveZip(snap!, zip);
        using (var archive = System.IO.Compression.ZipFile.OpenRead(zip))
            Assert.Contains(archive.Entries, e => e.FullName.EndsWith("macros-cache.txt"));
        Assert.EndsWith("-Raid-night.zip", BackupsPage.ZipName(snap!));

        page.DeleteForTest(snap!);
        Assert.DoesNotContain(page.Shown, b => b.Pinned);                  // hidden at once
        Assert.True(Directory.Exists(snap!.Path));                          // not yet deleted
        window.ClickUndo();
        Assert.Contains(page.Shown, b => b.Pinned);
        page.DeleteForTest(page.Shown.First(b => b.Pinned));
        window.ExpireToast();                                               // the note goes away: now it's deleted
        Assert.False(Directory.Exists(snap.Path));
        window.AllowClose();
    }

    [AvaloniaFact]
    public void Choose_what_syncs_opens_in_the_side_panel_and_saves_what_was_unticked()
    {
        var (service, _) = MakeService(setupComplete: true);
        WriteSetting(@"Realm\Thrall\SavedVariables\Bartender4.lua", "x");
        WriteSetting(@"SavedVariables\WeakAuras.lua", "x");
        service.Poll();
        var window = new MainWindow(new Host(service));
        window.Show();
        Actions.ChooseWhatSyncs(window, service.Workers[0]);
        Dispatcher.UIThread.RunJobs();
        Assert.True(window.DrawerOpen);
        Assert.Equal("Choose what syncs: _retail_", window.DrawerTitle);
        var view = Assert.IsType<SyncChoicesView>(window.DrawerContent);
        Assert.Equal(["Thrall - Realm"], view.CharacterNames);
        Assert.Equal(["Bartender4", "WeakAuras"], view.AddonNames);
        view.Filter("weak");
        view.SetCharacter(0, false);
        view.SetAddon(1, false);
        Assert.Equal(["Realm/Thrall"], view.Rules.Characters);
        Assert.Equal(["WeakAuras"], view.Rules.Addons);
        window.CloseDrawer();
        window.AllowClose();
    }

    [AvaloniaFact]
    public void Activity_computers_and_settings_pages_show_what_happened()
    {
        var (service, _) = MakeService(setupComplete: true);
        service.Poll();
        var window = new MainWindow(new Host(service, NewerUpdater(service)));
        window.Show();
        window.Navigate("Activity");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, ((ActivityPage)window.PageFor("Activity")).EntryCount);
        var entry = service.Activity.List()[0];
        Assert.StartsWith("Uploaded", entry.Headline);
        Assert.Contains("macros-cache.txt", ActivityPage.DetailsText(entry));

        window.Navigate("Computers");
        Assert.Contains("MacBook (this computer)", ((ComputersPage)window.PageFor("Computers")).Names);

        window.Navigate("Settings");
        var titles = ((SettingsPage)window.PageFor("Settings")).RowTitles;
        foreach (var t in new[] { "Appearance", "Language", "Notifications", "Don't shut down message", "Pause syncing", "Open Google Drive automatically", "Check for updates automatically", "Interface Sync 9.9.9 is available", "Report a problem", "Run setup again" })
            Assert.Contains(t, titles);
        Assert.Contains(titles, t => t.StartsWith("_retail_"));
        window.AllowClose();
    }

    [Fact]
    public void One_tray_click_opens_the_panel_and_two_open_the_window()
    {
        var clicks = new TrayClicks(TimeSpan.FromMilliseconds(500));
        var t = DateTime.UtcNow;
        Assert.Equal(TrayClickResult.OpenPanel, clicks.Click(t, false, null));
        Assert.Equal(TrayClickResult.OpenWindow, clicks.Click(t.AddMilliseconds(200), true, null));
        // A new click afterwards starts again; a click while the panel is open closes it (the press already hid it).
        Assert.Equal(TrayClickResult.OpenPanel, clicks.Click(t.AddSeconds(1), false, t.AddMilliseconds(200)));
        Assert.Equal(TrayClickResult.ClosePanel, clicks.Click(t.AddSeconds(5), false, t.AddMilliseconds(4900)));
        Assert.Equal(TrayClickResult.OpenWindow, clicks.Click(t.AddMilliseconds(5300), false, t.AddMilliseconds(4900)));
        Assert.Equal(TrayClickResult.ClosePanel, clicks.Click(t.AddSeconds(9), true, null));
    }

    private sealed class Probe : IGameProbe
    {
        public HashSet<int> Ended { get; } = [];
        public Dictionary<int, bool?> Windows { get; } = [];
        public bool HasEnded(int pid) => Ended.Contains(pid);
        public bool? HasWindow(int pid) => Windows.GetValueOrDefault(pid);
    }

    [Fact]
    public void The_game_counts_as_closing_once_its_window_is_gone_but_not_while_starting_or_changing_graphics()
    {
        var probe = new Probe();
        var said = new List<string>();
        var watch = new GameCloseWatch(probe, on => said.Add(on ? "closing" : "not closing"), () => said.Add("ended"));
        var t = DateTime.UtcNow;
        void Step(int ms) => watch.Step(t = t.AddMilliseconds(ms));
        watch.Track([7]);
        probe.Windows[7] = false;                         // starting: no window yet
        for (int i = 0; i < 20; i++) Step(250);
        probe.Windows[7] = true; Step(250);
        probe.Windows[7] = false; Step(250);              // the window is replaced
        probe.Windows[7] = true; Step(250);
        Assert.Empty(said);

        probe.Windows[7] = false; Step(250); Step(250); Step(250);
        Assert.Equal(["closing"], said);
        probe.Ended.Add(7); Step(250); Step(250);
        Assert.Equal(["closing", "ended"], said);
        watch.Track([]);
        Assert.Equal(["closing", "ended", "not closing"], said);
        Assert.False(watch.Watching);

        said.Clear();                                     // where windows can't be seen (a Mac): once the program ends
        watch.Track([8, 9]);
        Step(250);
        probe.Ended.Add(8); Step(250);
        Assert.Empty(said);                               // a second copy of the game still runs
        probe.Ended.Add(9); Step(250);
        Assert.Equal(["closing", "ended"], said);
    }

    [AvaloniaFact]
    public void Quitting_the_game_shows_dont_shut_down_until_the_cloud_app_had_time()
    {
        var (service, _) = MakeService(setupComplete: true);
        service.Poll();
        _clock.Advance(TimeSpan.FromMinutes(5));
        service.Poll();
        var app = service.Workers.Single().Version.FolderPath;
        _processes.Processes.Add(new ProcessEntry(100, "World of Warcraft", Path.Combine(app, "World of Warcraft.app", "Contents", "MacOS", "World of Warcraft")));
        _clock.Advance(TimeSpan.FromSeconds(15));
        service.Poll();
        var file = Path.Combine(app, "WTF", "Account", "PLAYER#1", "macros-cache.txt");
        File.WriteAllText(file, "played");
        File.SetLastWriteTimeUtc(file, _clock.UtcNow);
        Assert.Equal(AfterGameStage.None, service.AfterGame);
        Assert.Equal([100], service.RunningGames());
        service.GameClosing = true;                       // its window closed; the program is still saving
        Assert.Equal(AfterGameStage.Copying, service.AfterGame);

        var window = new UploadMessage(new Host(service));
        window.Show();
        Assert.Equal("Don't shut down or restart yet", window.Heading);
        service.Poll();
        window.Refresh();
        Dispatcher.UIThread.RunJobs();
        Assert.True(window.IsVisible);
        Assert.True(service.UploadDue == false);          // nothing is copied while the program runs
        _processes.Processes.Clear();
        _clock.Advance(TimeSpan.FromSeconds(2));
        service.Poll();
        service.GameClosing = false;
        Assert.Equal(AfterGameStage.Copying, service.AfterGame);
        window.Refresh();
        Assert.Equal("Hide", window.CloseLabel);
        _clock.Advance(TimeSpan.FromSeconds(4));
        service.Poll();
        window.Refresh();
        Assert.Equal("Don't shut down or restart yet", window.Heading);
        Assert.StartsWith("Google Drive is sending your WoW settings.", window.Message);
        Dispatcher.UIThread.RunJobs();
        if (Environment.GetEnvironmentVariable("UPLOAD_MESSAGE_PNG") is { } png) window.CaptureRenderedFrame()!.Save(png);
        _clock.Advance(SyncService.CloudSendTime);
        window.Refresh();
        Assert.Equal("You can shut down now", window.Heading);
        Assert.Equal("Close", window.CloseLabel);
        Dispatcher.UIThread.RunJobs();
        Assert.True(window.IsVisible);
        window.Close();
    }

    [AvaloniaFact]
    public void Tray_panel_shows_the_state_and_recent_activity()
    {
        var (service, _) = MakeService(setupComplete: true);
        service.Poll();
        var panel = new TrayPanel(new Host(service));
        panel.Show();
        panel.Refresh();
        Assert.Equal("Google Drive is sending your settings: don't shut down yet", panel.Detail);
        _clock.Advance(SyncService.CloudSendTime);
        panel.Refresh();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Everything is in sync", panel.Headline);
        Assert.EndsWith("safe to shut down", panel.Detail);
        Assert.Contains(panel.RecentTexts, t => t.StartsWith("Uploaded"));
        Assert.Equal(3, AppIcons.SyncingFrames.Count);
        panel.Close();
    }

    [AvaloniaFact]
    public void About_has_the_trademark_credit_and_every_menu_bar_state_has_an_icon()
    {
        Assert.Contains("World of Warcraft and Warcraft are trademarks or registered trademarks of Blizzard Entertainment, Inc.", Dialogs.AboutText);
        Assert.Contains("Not affiliated with, endorsed by or sponsored by Blizzard Entertainment", Dialogs.AboutText);
        foreach (var state in Enum.GetValues<OverallState>()) Assert.NotNull(AppIcons.For(state));
        Dialogs.About().Show();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void Settings_shows_the_update_with_its_own_update_button()
    {
        var (service, _) = MakeService(setupComplete: true);
        service.Poll();
        var installs = 0;
        var host = new InstallHost(service, NewerUpdater(service), () => installs++);
        var window = new MainWindow(host);
        window.Show();
        window.Navigate("Settings");
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(window.BarTitles, t => t.Contains("9.9.9"));            // General tab: the bar shows it
        window.Navigate("Settings", "Updates");
        Dispatcher.UIThread.RunJobs();
        var settings = (SettingsPage)window.PageFor("Settings");
        Assert.Equal("Interface Sync 9.9.9 is available", settings.UpdateCardTitle);
        Assert.DoesNotContain(window.BarTitles, t => t.Contains("9.9.9"));      // not twice on the Updates tab
        var update = AllButtons(settings).Single(b => ButtonText(b) == "Download update" || ButtonText(b) == "Update now");
        update.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        Assert.Equal(1, installs);
        window.Navigate("Home");
        Assert.Contains(window.BarTitles, t => t.Contains("9.9.9"));            // other pages still show it
        window.AllowClose();
    }

    [AvaloniaFact]
    public void Skip_this_version_hides_the_update_everywhere_but_Settings_which_can_undo_it()
    {
        var (service, _) = MakeService(setupComplete: true);
        service.Poll();
        var updater = NewerUpdater(service);
        var window = new MainWindow(new Host(service, updater));
        window.Show();
        window.Refresh();
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(window.BarTitles, t => t.Contains("9.9.9"));
        AllButtons(window).Single(b => ButtonText(b) == "Skip this version")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        window.Refresh();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("9.9.9", service.Settings.SkippedVersion);
        Assert.DoesNotContain(window.BarTitles, t => t.Contains("9.9.9"));

        window.Navigate("Settings", "Updates");
        Dispatcher.UIThread.RunJobs();
        var settings = (SettingsPage)window.PageFor("Settings");
        Assert.Equal("Interface Sync 9.9.9 is available", settings.UpdateCardTitle);   // still installable from here
        Assert.Contains(AllTexts(settings), t => t.Contains("You chose to skip this version"));
        AllButtons(settings).Single(b => ButtonText(b) == "Don't skip")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        Assert.Null(service.Settings.SkippedVersion);
        Assert.Equal(OperatingSystem.IsWindows(), AllTexts(settings).Contains("Install updates automatically"));
        window.AllowClose();
    }

    [AvaloniaFact]
    public void The_Mac_update_window_downloads_skips_or_waits()
    {
        int downloads = 0, skips = 0;
        Avalonia.Controls.Window Make() => Dialogs.UpdateAvailable("Interface Sync 9.9.9 is available", "You have 3.0.0.", () => downloads++, () => skips++, () => { });
        void Press(Avalonia.Controls.Window w, string label) =>
            AllButtons(w).Single(b => ButtonText(b) == label).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));

        var w = Make(); w.Show(); Press(w, "Download update");
        Assert.Equal((1, 0, false), (downloads, skips, w.IsVisible));
        w = Make(); w.Show(); Press(w, "Skip this version");
        Assert.Equal((1, 1, false), (downloads, skips, w.IsVisible));
        w = Make(); w.Show(); Press(w, "Later");
        Assert.Equal((1, 1, false), (downloads, skips, w.IsVisible));
    }

    [AvaloniaFact]
    public void Settings_tabs_show_one_section_at_a_time_from_its_top()
    {
        var (service, _) = MakeService(setupComplete: true);
        service.Poll();
        var window = new MainWindow(new Host(service, NewerUpdater(service))) { Width = 1100, Height = 760 };
        window.AnimationsOff();
        window.Show();
        window.Navigate("Settings");
        Dispatcher.UIThread.RunJobs();
        var settings = (SettingsPage)window.PageFor("Settings");
        Assert.Equal("General", settings.CurrentSection);
        var expect = new Dictionary<string, string>
        {
            ["General"] = "Appearance", ["Sync"] = "Pause syncing", ["Cloud"] = Os.IsMac ? "Keep it on this Mac" : "Keep it on this computer",
            ["Updates"] = "Get beta versions", ["Advanced"] = "Run setup again",
        };
        foreach (var section in SettingsPage.SectionNames.Reverse().Concat(SettingsPage.SectionNames))
        {
            var tab = AllButtons(settings).Single(b => ButtonText(b) == section);
            tab.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(section, settings.CurrentSection);
            var texts = AllTexts(settings);
            Assert.Contains(expect[section], texts);
            foreach (var (other, title) in expect)
                if (other != section) Assert.DoesNotContain(title, texts);       // only the open tab's settings
        }
        // "Update now" elsewhere opens Settings on the Updates tab
        window.Navigate("Home");
        window.Navigate("Settings", "Updates");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Updates", settings.CurrentSection);
        Assert.Contains("Get beta versions", AllTexts(settings));
        window.AllowClose();
    }

    [AvaloniaFact]
    public void A_long_state_on_a_version_tile_neither_covers_its_name_nor_leaves_the_tile()
    {
        var (service, _) = MakeService(setupComplete: true);
        service.Poll();
        var worker = service.Workers[0];
        worker.State.Conflict = new InterfaceSync.Core.Sync.ConflictInfo { Reason = "Settings changed on this PC and on another PC since the last sync." };
        var window = new MainWindow(new Host(service)) { Width = 1100, Height = 760 };
        window.Show();
        window.Navigate("Home");
        window.Refresh();
        Dispatcher.UIThread.RunJobs();
        var home = (HomePage)window.PageFor("Home");
        Assert.Contains($"{worker.Version.FolderName}: Choose which settings to keep", home.TileTexts);   // short, and no "this PC" on a Mac

        Avalonia.Rect Bounds(Avalonia.Visual v) => new(v.TranslatePoint(new Avalonia.Point(0, 0), window)!.Value, v.Bounds.Size);
        var texts = home.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().ToList();
        var name = texts.First(t => t.Text == worker.Version.FolderName);
        var state = texts.First(t => t.Text == "Choose which settings to keep");
        var tile = name.GetVisualAncestors().OfType<Avalonia.Controls.Border>().First(b => b.Width == 330);
        Assert.False(Bounds(name).Intersects(Bounds(state)));
        Assert.True(Bounds(tile).Contains(Bounds(state)));

        // Even a state too long for the tile ends inside it.
        var pill = Ui.Pill(new string('x', 200), "InterfaceSyncWarning");
        pill.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        var holder = new Avalonia.Controls.Border { Width = 296, Child = pill };
        var probe = new Avalonia.Controls.Window { Content = holder, Width = 400, Height = 100 };
        probe.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.True(pill.Bounds.Width <= 296);
        probe.Close();
        window.AllowClose();
    }

    [AvaloniaFact]
    public void Choose_which_to_keep_names_this_kind_of_computer()
    {
        var c = new InterfaceSync.Core.Sync.ConflictInfo
        {
            Reason = "Settings changed on this PC and on another PC since the last sync.",
            LocalMachine = "GAMING-RIG", CloudPushedBy = "LAPTOP",
            LocalNewestUtc = DateTime.UtcNow.AddHours(-18), CloudNewestUtc = DateTime.UtcNow.AddHours(-1),
        };
        var w = Dialogs.ChooseKeep("_retail_", c, _ => { });
        w.Show();
        Dispatcher.UIThread.RunJobs();
        var texts = AllTexts(w);
        var other = Os.IsMac ? "PC" : "Mac";
        Assert.Contains($"This {Os.Machine} (GAMING-RIG)", texts);
        Assert.Contains(AllButtons(w), b => ButtonText(b) == $"Keep this {Os.Machine}'s settings");
        Assert.Contains($"Settings changed on this {Os.Machine} and on another computer since the last sync.", texts);
        Assert.DoesNotContain(texts, t => t.Contains($"this {other}", StringComparison.OrdinalIgnoreCase) || t.Contains($"This {other}"));
        Assert.Contains("Cloud copy (from LAPTOP)", texts);
        w.Close();
    }

    [AvaloniaFact]
    public void The_updated_note_goes_away_when_dismissed_and_stays_away()
    {
        var (service, _) = MakeService(setupComplete: true);
        service.Poll();
        var window = new MainWindow(new Host(service));
        window.Show();
        window.ShowUpdated();
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(window.BarTitles, t => t.StartsWith("Updated to version"));
        var close = AllButtons(window).Single(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Dismiss"
            && Avalonia.VisualTree.VisualExtensions.GetVisualAncestors(b).OfType<Avalonia.Controls.Border>().Any(x => x.Tag is string t && t.StartsWith("Updated to version")));
        close.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain(window.BarTitles, t => t.StartsWith("Updated to version"));
        window.Refresh();
        window.Navigate("Activity");
        window.Navigate("Home");
        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain(window.BarTitles, t => t.StartsWith("Updated to version"));
        window.AllowClose();
    }

    [AvaloniaFact]
    public void Addons_that_arent_installed_are_left_out_listed_apart_and_can_be_cleaned_up_with_undo()
    {
        var (service, _) = MakeService(setupComplete: true);
        var addOns = Path.Combine(_root, "Applications", "World of Warcraft", "_retail_", "Interface", "AddOns", "Bartender4");
        Directory.CreateDirectory(addOns);
        File.WriteAllText(Path.Combine(addOns, "Bartender4.toc"), "x");
        WriteSetting(@"SavedVariables\Bartender4.lua", "installed");
        WriteSetting(@"SavedVariables\WeakAuras.lua", "removed long ago");
        WriteSetting(@"Realm\Thrall\SavedVariables\WeakAuras.lua", "removed long ago");
        service.Start();
        service.Poll();
        var worker = service.Workers[0];
        Assert.Equal(["Bartender4"], worker.Rules.InstalledAddons);

        var window = new MainWindow(new Host(service));
        window.Show();
        Actions.ChooseWhatSyncs(window, worker);
        Dispatcher.UIThread.RunJobs();
        var view = Assert.IsType<SyncChoicesView>(window.DrawerContent);
        Assert.True(view.LeaveOutUninstalled);
        Assert.Equal(["Bartender4"], view.AddonNames);                       // only what's installed can be ticked
        Assert.Equal(["WeakAuras"], view.NotInstalled);
        Assert.True(view.CleanUpOffered);

        var weak = Path.Combine(Account, "SavedVariables", "WeakAuras.lua");
        Actions.CleanUpUninstalledAddons(window, worker, "1 KB");
        Dispatcher.UIThread.RunJobs();
        Assert.False(File.Exists(weak));
        Assert.StartsWith("Removed the settings of 1 addon that isn't installed", window.ToastText);
        window.ClickUndo();
        Dispatcher.UIThread.RunJobs();
        Assert.True(File.Exists(weak));
        Assert.Equal("Put back.", window.ToastText);
        window.AllowClose();
    }

    private sealed class InstallHost(SyncService service, InterfaceSync.Core.Updates.Updater updater, Action install) : IAppHost
    {
        public SyncService Service { get; } = service;
        public InterfaceSync.Core.Updates.Updater? Updater => updater;
        public void Run(Action work, Action? afterOnUi = null) { work(); if (afterOnUi != null) Dispatcher.UIThread.Post(afterOnUi); }
        public void InstallUpdate() => install();
    }

    private static IEnumerable<Avalonia.Controls.Button> AllButtons(Avalonia.Visual root) =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(root).OfType<Avalonia.Controls.Button>();

    private static List<string> AllTexts(Avalonia.Visual root) =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(root).OfType<Avalonia.Controls.TextBlock>().Select(t => t.Text ?? "").ToList();

    private static string ButtonText(Avalonia.Controls.Button b) => b.Content switch
    {
        string s => s,
        Avalonia.Controls.StackPanel p => p.Children.OfType<Avalonia.Controls.TextBlock>().FirstOrDefault()?.Text ?? "",
        _ => "",
    };

    /// <summary>
    /// Pictures of the windows in both themes (and German) for review, when INTERFACESYNC_SCREENSHOTS names a folder
    /// (CI prints them with the build). Does nothing otherwise.
    /// </summary>
    [AvaloniaFact]
    public void Screenshots_for_review()
    {
        var folder = Environment.GetEnvironmentVariable("INTERFACESYNC_SCREENSHOTS");
        if (string.IsNullOrEmpty(folder)) return;
        Directory.CreateDirectory(folder);
        void Save(Avalonia.Controls.Window w, string name) { Dispatcher.UIThread.RunJobs(); w.CaptureRenderedFrame()?.Save(Path.Combine(folder, name + ".png")); }

        var (setupService, setupDrive) = MakeService(setupComplete: false);
        foreach (var theme in new[] { AppTheme.Dark, AppTheme.Light })
        {
            Look.Apply(theme);
            var setup = new SetupWindow(new Host(setupService));
            setup.Show();
            for (int i = 1; ; i++)
            {
                Save(setup, $"setup-{theme}-{i}-{setup.CurrentStep.Replace(' ', '-')}");
                if (setup.CurrentStep == "Finish") break;
                setup.ClickNext();
            }
            setup.Close();
        }
        _ = setupDrive;

        var (service, myDrive) = MakeService(setupComplete: true);
        Directory.CreateDirectory(Path.Combine(myDrive, "InterfaceSync (1)", "_retail_"));
        File.WriteAllText(Path.Combine(myDrive, "InterfaceSync (1)", "_retail_", "x.lua"), "x");
        WriteSetting(@"SavedVariables\Details.lua", "d");
        WriteSetting(@"SavedVariables\WeakAuras.lua", "w");
        WriteSetting(@"Silvermoon\Thrall\SavedVariables\Bartender4.lua", "b");
        WriteSetting(@"Silvermoon\Jaina\macros-cache.txt", "j");
        WriteSetting(@"SavedVariables\OldRaidFrames.lua", new string('x', 40_000));
        foreach (var addon in new[] { "Details", "Bartender4" })
        {
            var dir = Path.Combine(_root, "Applications", "World of Warcraft", "_retail_", "Interface", "AddOns", addon);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, addon + ".toc"), "x");
        }
        service.Start();
        service.Poll();
        service.Activity.Add(InterfaceSync.Core.Sync.ActivityEntry.ForFiles(DateTime.UtcNow.AddMinutes(-3), "_retail_", InterfaceSync.Core.Sync.ActivityKind.Downloaded,
            [@"PLAYER#1\SavedVariables\Details.lua", @"PLAYER#1\SavedVariables\WeakAuras.lua", @"PLAYER#1\bindings-cache.wtf"], "LAPTOP"));
        service.SaveSnapshot(service.Workers[0], "Before the raid UI rework");
        var updater = NewerUpdater(service);
        try
        {
            foreach (var (theme, lang) in new[] { (AppTheme.Dark, "en"), (AppTheme.Light, "en"), (AppTheme.Dark, "de") })
            {
                Look.Apply(theme);
                InterfaceSync.Core.Localization.L.Use(lang);
                var tag = lang == "en" ? theme.ToString() : $"{theme}-{lang}";
                var window = new MainWindow(new Host(service, updater)) { Width = 1100, Height = 760 };
                window.AnimationsOff();
                window.Show();
                foreach (var page in MainWindow.PageKeys)
                {
                    window.Navigate(page, page == "Backups" ? "_retail_" : null);
                    window.Refresh();
                    Save(window, $"main-{tag}-{page}");
                }
                window.Navigate("Settings", "Updates");     // a tab: only the Updates settings
                Dispatcher.UIThread.RunJobs();
                Save(window, $"main-{tag}-Settings-Updates");
                window.Navigate("Home");
                Actions.ChooseWhatSyncs(window, service.Workers[0]);
                Save(window, $"main-{tag}-choose-what-syncs");
                window.CloseDrawer();
                window.ShowToast("_retail_ is back as it was on Mon 23 Nov, 18:16.", undo: () => { });
                Save(window, $"main-{tag}-undo-note");
                window.AllowClose();

                var panel = new TrayPanel(new Host(service, updater));
                panel.Show();
                panel.Refresh();
                Save(panel, $"panel-{tag}");
                panel.Close();
            }
        }
        finally
        {
            InterfaceSync.Core.Localization.L.Use("en");
            Look.Apply(AppTheme.System);
        }
    }
}
