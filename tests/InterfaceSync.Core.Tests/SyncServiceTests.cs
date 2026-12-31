using InterfaceSync.Core.Abstractions;
using InterfaceSync.Core.Detection;
using InterfaceSync.Core.Logging;
using InterfaceSync.Core.Platform;
using InterfaceSync.Core.Service;
using InterfaceSync.Core.Settings;
using InterfaceSync.Core.Sync;
using InterfaceSync.Core.Tests.Fakes;
using Xunit;

namespace InterfaceSync.Core.Tests;

public sealed class SyncServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "interfacesync-service", Guid.NewGuid().ToString("N"));
    private readonly FakeClock _clock = new(new DateTime(2026, 11, 18, 18, 0, 0, DateTimeKind.Utc));
    private readonly FakeProcessList _processes = new();
    private readonly FakeEnvironment _env;
    private readonly string _wow;
    private readonly PhysicalFileSystem _fs = new();
    private readonly List<Notice> _notices = [];

    public SyncServiceTests()
    {
        _env = new FakeEnvironment
        {
            LocalAppData = Path.Combine(_root, "LocalAppData"),
            UserProfile = Path.Combine(_root, "Users", "Player"),
            ProgramData = Path.Combine(_root, "ProgramData"),
        };
        _wow = Path.Combine(_root, "World of Warcraft");
        foreach (var v in new[] { "_retail_", "_forever_" })
        {
            Directory.CreateDirectory(Path.Combine(_wow, v, "WTF", "Account", "PLAYER#1"));
            File.WriteAllText(Path.Combine(_wow, v, "Wow.exe"), "exe");
            File.WriteAllText(Path.Combine(_wow, v, "WTF", "Account", "PLAYER#1", "macros-cache.txt"), v);
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string MirrorDrive => Path.Combine(_env.UserProfile, "My Drive");

    private SyncService Service(Action<AppSettings>? configure = null)
    {
        var paths = new AppPaths(_env.LocalAppData);
        var settings = new AppSettings { WowInstallOverride = _wow, SetupComplete = true };
        settings.EnabledVersions["_retail_"] = true;
        settings.EnabledVersions["_forever_"] = true;
        configure?.Invoke(settings);
        new SettingsStore(_fs, paths.Data).Save(settings);
        var service = new SyncService(_fs, new FakeRegistry(), _processes, _env, _clock, new MemoryLog(), paths, "HomePC");
        service.NoticeRaised += _notices.Add;
        return service;
    }

    private void Launch(string version) =>
        _processes.Processes.Add(new ProcessEntry(100, "Wow", Path.Combine(_wow, version, "Wow.exe")));

    private void PollAfter(SyncService s, TimeSpan wait)
    {
        _clock.Advance(wait);
        s.Poll();
    }

    [Fact]
    public void Runs_each_enabled_version_on_its_own_and_one_running_does_not_block_the_other()
    {
        Directory.CreateDirectory(MirrorDrive);
        var s = Service();
        s.Start();
        Assert.Equal(2, s.Workers.Count);

        s.Poll();                                            // first sync: cloud empty, both pushed
        Assert.True(File.Exists(Path.Combine(MirrorDrive, "InterfaceSync", "_retail_", "WTF-Account", "PLAYER#1", "macros-cache.txt")));
        Assert.True(File.Exists(Path.Combine(MirrorDrive, "InterfaceSync", "_forever_", "WTF-Account", "PLAYER#1", "macros-cache.txt")));
        Assert.Equal(OverallState.InSync, s.State);

        Launch("_forever_");                                 // Forever runs; retail is closed
        PollAfter(s, TimeSpan.FromSeconds(15));
        Assert.Equal(OverallState.Waiting, s.State);
        Assert.Equal(SyncStatus.GameRunning, s.Workers.Single(w => w.Version.FolderName == "_forever_").Status);
        Assert.Equal(SyncStatus.Idle, s.Workers.Single(w => w.Version.FolderName == "_retail_").Status);

        File.WriteAllText(Path.Combine(_wow, "_retail_", "WTF", "Account", "PLAYER#1", "macros-cache.txt"), "retail changed");
        Assert.Equal(SyncOutcome.Pushed, s.Workers.Single(w => w.Version.FolderName == "_retail_").SyncNow());

        _processes.Processes.Clear();
        File.WriteAllText(Path.Combine(_wow, "_forever_", "WTF", "Account", "PLAYER#1", "macros-cache.txt"), "forever changed");
        PollAfter(s, TimeSpan.FromSeconds(15));             // exit seen
        PollAfter(s, TimeSpan.FromSeconds(15));             // pushed
        Assert.Equal("forever changed",
            File.ReadAllText(Path.Combine(MirrorDrive, "InterfaceSync", "_forever_", "WTF-Account", "PLAYER#1", "macros-cache.txt")));
        Assert.Equal(OverallState.InSync, s.State);
    }

    [Fact]
    public void Only_versions_switched_on_are_synced()
    {
        Directory.CreateDirectory(MirrorDrive);
        var s = Service(c => c.EnabledVersions["_forever_"] = false);
        s.Start();
        s.Poll();
        Assert.Equal(["_retail_"], s.Workers.Select(w => w.Version.FolderName));
        Assert.False(Directory.Exists(Path.Combine(MirrorDrive, "InterfaceSync", "_forever_")));

        var none = Service(c => c.EnabledVersions.Clear());
        none.Start();
        Assert.Equal((OverallState.NeedsAttention, "No game version is switched on"), (none.State, none.StateText));
    }

    [Fact]
    public void Drive_not_yet_mounted_at_login_waits_quietly_then_syncs_when_it_appears()
    {
        var s = Service();
        s.Start();
        Assert.Equal(OverallState.Waiting, s.State);
        PollAfter(s, TimeSpan.FromMinutes(1));
        Assert.Empty(_notices);                              // within the grace period

        Directory.CreateDirectory(MirrorDrive);              // Drive for desktop finishes starting
        PollAfter(s, TimeSpan.FromSeconds(15));
        Assert.Equal(2, s.Workers.Count);
        Assert.True(Directory.Exists(Path.Combine(MirrorDrive, "InterfaceSync", "_retail_", "WTF-Account")));
        Assert.Empty(_notices);
    }

    [Fact]
    public void Drive_missing_for_three_minutes_raises_one_notice()
    {
        var s = Service();
        s.Start();
        for (int i = 0; i < 16; i++) PollAfter(s, TimeSpan.FromSeconds(15));
        Assert.Equal(OverallState.NeedsAttention, s.State);
        var notice = Assert.Single(_notices);
        Assert.Equal(NoticeKind.DriveNotFound, notice.Kind);
    }

    [Fact]
    public void Drive_folder_moved_while_running_is_followed()
    {
        var oldDrive = Path.Combine(_root, "OldDrive", "My Drive");
        Directory.CreateDirectory(oldDrive);
        var s = Service(c => c.DriveOverride = oldDrive);
        s.Start();
        s.Poll();
        Assert.True(Directory.Exists(Path.Combine(oldDrive, "InterfaceSync", "_retail_", "WTF-Account")));

        // Player switches Drive to mirror mode: the old folder disappears, contents arrive in %USERPROFILE%\My Drive.
        Directory.CreateDirectory(Path.GetDirectoryName(MirrorDrive)!);
        Directory.Move(oldDrive, MirrorDrive);
        PollAfter(s, TimeSpan.FromSeconds(15));

        Assert.Equal(MirrorDrive, s.Drive!.MyDrivePath);
        Assert.All(s.Workers, w => Assert.StartsWith(MirrorDrive, w.Cloud.Account));
        Assert.Equal(OverallState.InSync, s.State);
    }

    [Fact]
    public void Conflict_raises_a_single_notice_until_resolved()
    {
        Directory.CreateDirectory(MirrorDrive);
        var s = Service(c => c.EnabledVersions["_forever_"] = false);
        s.Start();
        s.Poll();
        var retail = s.Workers.Single();

        // Another PC pushes while this PC changes settings too.
        var commit = CommitFile.TryRead(_fs, retail.Cloud.CommitFile)!;
        // Both changed at about the same time, so neither is clearly the later session.
        commit.CommitId = "other-pc";
        commit.PushedBy = "WorkLaptop";
        commit.Files = commit.Files.Select((f, i) => i == 0 ? f with { LastWriteUtc = _clock.UtcNow } : f).ToList();
        commit.Write(_fs, retail.Cloud.CommitFile);
        var edited = Path.Combine(_wow, "_retail_", "WTF", "Account", "PLAYER#1", "macros-cache.txt");
        File.WriteAllText(edited, "local edit");
        File.SetLastWriteTimeUtc(edited, _clock.UtcNow);

        PollAfter(s, TimeSpan.FromSeconds(15));
        PollAfter(s, TimeSpan.FromSeconds(15));
        Assert.Equal(OverallState.NeedsAttention, s.State);
        Assert.Equal(NoticeKind.Conflict, Assert.Single(_notices).Kind);

        Assert.Equal(SyncOutcome.Pushed, s.Resolve(retail, KeepChoice.Local));
        Assert.Equal(OverallState.InSync, s.State);
    }

    // ---------------------------------------------------------------- the cloud app is closed

    private void InstallGoogleDrive()
    {
        var programs = Path.Combine(_root, "Program Files");
        _env.Variables["ProgramFiles"] = programs;
        foreach (var version in new[] { "99.0.1.0", "120.0.1.0" })
        {
            // Joined as the app does, so it is found on every system the tests run on.
            var folder = PathUtil.Join(PathUtil.Join(programs, @"Google\Drive File Stream"), version);
            Directory.CreateDirectory(folder);
            File.WriteAllText(PathUtil.Join(folder, "GoogleDriveFS.exe"), "exe");
        }
    }

    private ProcessEntry RunGoogleDrive()
    {
        var p = new ProcessEntry(7, "GoogleDriveFS", null);
        _processes.Processes.Add(p);
        return p;
    }

    [Fact]
    public void With_Google_Drive_closed_an_upload_waits_says_so_and_goes_out_after_it_opens()
    {
        Directory.CreateDirectory(MirrorDrive);
        InstallGoogleDrive();
        var drive = RunGoogleDrive();
        var s = Service(c => c.EnabledVersions["_forever_"] = false);
        s.Start();
        s.Poll();
        var retail = s.Workers.Single();
        Assert.Equal(OverallState.InSync, s.State);
        var uploaded = retail.State.LastCommitId;
        _notices.Clear();

        _processes.Processes.Remove(drive);
        Launch("_retail_");
        PollAfter(s, TimeSpan.FromSeconds(15));
        var file = Path.Combine(_wow, "_retail_", "WTF", "Account", "PLAYER#1", "macros-cache.txt");
        File.WriteAllText(file, "played with Drive closed");
        File.SetLastWriteTimeUtc(file, _clock.UtcNow);
        for (int i = 0; i < 12; i++) PollAfter(s, TimeSpan.FromSeconds(15));
        Assert.Equal("Google Drive isn't running", Assert.Single(_notices).Title);
        _processes.Processes.Clear();                                   // the game closes
        PollAfter(s, TimeSpan.FromSeconds(15));
        PollAfter(s, TimeSpan.FromSeconds(15));

        Assert.Equal(uploaded, CommitFile.TryRead(_fs, retail.Cloud.CommitFile)!.CommitId);
        Assert.True(s.UploadDue);
        Assert.False(s.WatchClosely);
        Assert.Equal(OverallState.NeedsAttention, s.State);
        Assert.Equal("Not uploaded yet: Google Drive isn't running", StatusWords.ShutdownLine(s));
        Assert.EndsWith("GoogleDriveFS.exe", s.ClosedCloudApp);
        Assert.Contains("120.0.1.0", s.ClosedCloudApp);
        Assert.Equal(["Google Drive isn't running", "Your settings aren't uploaded yet"], _notices.Select(n => n.Title));
        Assert.DoesNotContain(_notices, n => n.Kind == NoticeKind.Uploaded);
        s.SyncNow();                                                    // can't help either, and doesn't pretend to
        Assert.Equal(uploaded, CommitFile.TryRead(_fs, retail.Cloud.CommitFile)!.CommitId);
        Assert.False(s.FinishUploads(TimeSpan.FromSeconds(1)));         // shutting down: kept for next time
        Assert.True(retail.State.PendingPush);

        RunGoogleDrive();
        PollAfter(s, TimeSpan.FromSeconds(15));
        Assert.Equal(uploaded, CommitFile.TryRead(_fs, retail.Cloud.CommitFile)!.CommitId);   // newer settings first
        for (int i = 0; i < 13; i++) PollAfter(s, TimeSpan.FromSeconds(15));
        Assert.NotEqual(uploaded, CommitFile.TryRead(_fs, retail.Cloud.CommitFile)!.CommitId);
        Assert.Equal(OverallState.InSync, s.State);
        Assert.Equal(NoticeKind.Uploaded, _notices[^1].Kind);
    }

    [Fact]
    public void After_a_game_the_player_is_kept_from_shutting_down_until_the_cloud_app_had_time_to_send()
    {
        Directory.CreateDirectory(MirrorDrive);
        InstallGoogleDrive();
        RunGoogleDrive();
        var s = Service();
        s.Start();
        for (int i = 0; i < 20; i++) PollAfter(s, TimeSpan.FromSeconds(15));
        Assert.Equal(AfterGameStage.None, s.AfterGame);
        Assert.False(s.ShutdownCouldLoseSettings);
        Assert.Equal("In sync: safe to shut down", StatusWords.ShutdownLine(s));

        void Play(string contents)
        {
            Launch("_retail_");
            PollAfter(s, TimeSpan.FromSeconds(15));
            Assert.Equal(AfterGameStage.None, s.AfterGame);
            var file = Path.Combine(_wow, "_retail_", "WTF", "Account", "PLAYER#1", "macros-cache.txt");
            File.WriteAllText(file, contents);
            File.SetLastWriteTimeUtc(file, _clock.UtcNow);
            _processes.Processes.RemoveAll(p => p.Name == "Wow");
        }
        Play("evening");
        PollAfter(s, TimeSpan.FromSeconds(2));
        Assert.Equal(AfterGameStage.Copying, s.AfterGame);
        PollAfter(s, TimeSpan.FromSeconds(4));
        Assert.Equal(AfterGameStage.Sending, s.AfterGame);
        Assert.True(s.ShutdownCouldLoseSettings);
        Assert.Equal(SyncService.FastPollInterval, s.NextPollIn);
        Assert.Equal("Google Drive is sending your settings: don't shut down yet", StatusWords.ShutdownLine(s));
        PollAfter(s, SyncService.CloudSendTime);
        Assert.Equal(AfterGameStage.None, s.AfterGame);
        Assert.False(s.ShutdownCouldLoseSettings);

        // Shutting down before the app even noticed the game closed: copied, then the cloud app gets its time.
        Play("quit and shut down at once");
        Assert.True(s.ShutdownCouldLoseSettings);
        var held = TimeSpan.Zero;
        Assert.True(s.FinishBeforeShutdown(TimeSpan.FromSeconds(20), t => { held += t; _clock.Advance(t); }));
        Assert.Equal(SyncService.CloudSendTime, held);
        var cloud = s.Workers.Single(w => w.Version.FolderName == "_retail_").Cloud.Account;
        Assert.Equal("quit and shut down at once", File.ReadAllText(Path.Combine(cloud, "PLAYER#1", "macros-cache.txt")));
    }

    [Fact]
    public void Google_Drive_is_opened_once_when_closed_but_never_during_a_game_or_against_the_players_wish()
    {
        Directory.CreateDirectory(MirrorDrive);
        InstallGoogleDrive();
        var s = Service();
        var started = new List<string>();
        s.StartProgram = (program, _) => { started.Add(program); RunGoogleDrive(); };
        s.Start();
        void Wait(int minutes) { for (int i = 0; i < minutes * 4; i++) PollAfter(s, TimeSpan.FromSeconds(15)); }

        Launch("_retail_");
        Wait(5);
        Assert.Empty(started);                                          // playing: only told
        Assert.Equal(NoticeKind.CloudAppClosed, Assert.Single(_notices).Kind);
        _processes.Processes.Clear();
        PollAfter(s, TimeSpan.FromSeconds(15));
        Assert.EndsWith("GoogleDriveFS.exe", Assert.Single(started));   // right after the game
        Wait(5);
        Assert.Equal(OverallState.InSync, s.State);

        _processes.Processes.Clear();                                   // the player closes it again
        Wait(90);
        Assert.Single(started);
        Assert.Equal(OverallState.NeedsAttention, s.State);

        RunGoogleDrive();
        Wait(1);
        s.SavePreference(x => x.OpenCloudApp = false);
        _processes.Processes.Clear();
        Wait(5);
        Assert.Single(started);                                         // switched off
        RunGoogleDrive();
        Wait(1);
        s.SavePreference(x => x.OpenCloudApp = true);
        _processes.Processes.Clear();
        Wait(5);
        Assert.Equal(2, started.Count);                                 // a new outage, much later
    }

    [Theory]
    [InlineData(CloudProvider.GoogleDrive, @"C:\Program Files\Google\Drive File Stream\120.0.1.0\GoogleDriveFS.exe", "GoogleDriveFS")]
    [InlineData(CloudProvider.OneDrive, @"C:\Users\Player\AppData\Local\Microsoft\OneDrive\OneDrive.exe", "OneDrive")]
    [InlineData(CloudProvider.OneDrive, @"C:\Program Files\Microsoft OneDrive\OneDrive.exe", "OneDrive")]
    [InlineData(CloudProvider.Dropbox, @"C:\Program Files (x86)\Dropbox\Client\Dropbox.exe", "Dropbox")]
    [InlineData(CloudProvider.ICloudDrive, @"C:\Users\Player\AppData\Local\Packages\AppleInc.iCloud_nzyj5cx40ttqa\x.dat", "iCloudDrive")]
    [InlineData(CloudProvider.ICloudDrive, @"C:\Users\Player\AppData\Local\Packages\AppleInc.iCloud_nzyj5cx40ttqa\x.dat", "iCloudHome")]
    public void Every_cloud_app_on_Windows_is_noticed_when_closed(CloudProvider provider, string installed, string process)
    {
        var env = new FakeEnvironment();
        env.Variables["ProgramFiles"] = @"C:\Program Files";
        env.Variables["ProgramFiles(x86)"] = @"C:\Program Files (x86)";
        var processes = new FakeProcessList();
        var fs = new InMemoryFileSystem();
        Assert.Null(CloudApp.InstalledButClosed(fs, processes, env, provider));      // not installed: can't tell
        fs.File(installed, "x");
        Assert.Equal(provider == CloudProvider.ICloudDrive ? CloudApp.ICloudStoreApp : installed,
            CloudApp.InstalledButClosed(fs, processes, env, provider));
        processes.Processes.Add(new ProcessEntry(1, process, null));
        Assert.Null(CloudApp.InstalledButClosed(fs, processes, env, provider));
    }

    [Theory]
    [InlineData(CloudProvider.GoogleDrive, "Google Drive")]
    [InlineData(CloudProvider.OneDrive, "OneDrive")]
    [InlineData(CloudProvider.Dropbox, "Dropbox")]
    [InlineData(CloudProvider.ICloudDrive, null)]                                    // part of macOS: always there
    public void Every_cloud_app_on_a_Mac_is_noticed_when_closed(CloudProvider provider, string? name)
    {
        var env = FakeEnvironment.Mac();
        var processes = new FakeProcessList();
        var fs = new InMemoryFileSystem();
        if (name != null) fs.File($"/Applications/{name}.app/Contents/Info.plist", "x");
        Assert.Equal(name == null ? null : $"/Applications/{name}.app", CloudApp.InstalledButClosed(fs, processes, env, provider));
        processes.Processes.Add(new ProcessEntry(1, name ?? "bird", null));
        Assert.Null(CloudApp.InstalledButClosed(fs, processes, env, provider));
    }

    [Fact]
    public void Says_so_when_opening_Google_Drive_did_not_help()
    {
        Directory.CreateDirectory(MirrorDrive);
        InstallGoogleDrive();
        var s = Service();
        int tries = 0;
        s.StartProgram = (_, _) => tries++;
        s.Start();
        for (int i = 0; i < 10; i++) PollAfter(s, TimeSpan.FromSeconds(15));
        Assert.Equal(1, tries);
        Assert.Empty(_notices);                                         // still starting
        for (int i = 0; i < 10; i++) PollAfter(s, TimeSpan.FromSeconds(15));
        Assert.Equal(1, tries);
        Assert.Equal(NoticeKind.CloudAppClosed, Assert.Single(_notices).Kind);
    }

    [Theory]
    [InlineData("GoogleDriveFS.exe", "\"C:\\Program Files\\Google\\Drive File Stream\\1.0\\GoogleDriveFS.exe\" --quiet-option", "--quiet-option")]
    [InlineData("GoogleDriveFS.exe", null, "")]
    [InlineData("OneDrive.exe", null, "/background")]
    public void The_cloud_app_starts_with_its_own_sign_in_options(string exe, string? entry, string expected)
    {
        var registry = new FakeRegistry();
        if (entry != null) registry.SetString(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", "Cloud", entry);
        Assert.Equal(expected, CloudApp.QuietArguments(registry, _env, @"C:\Program Files\Cloud\" + exe));
    }

    [Fact]
    public void A_short_restart_of_the_cloud_app_or_one_not_found_raises_no_alarm()
    {
        Directory.CreateDirectory(MirrorDrive);
        var s = Service();
        s.Start();
        for (int i = 0; i < 20; i++) PollAfter(s, TimeSpan.FromSeconds(15));      // not in its usual place: can't tell
        Assert.Null(s.ClosedCloudApp);
        Assert.Equal(OverallState.InSync, s.State);

        InstallGoogleDrive();
        PollAfter(s, TimeSpan.FromSeconds(15));
        Assert.Equal(OverallState.Waiting, s.State);
        PollAfter(s, TimeSpan.FromSeconds(15));
        RunGoogleDrive();
        PollAfter(s, TimeSpan.FromSeconds(15));
        Assert.Equal(OverallState.InSync, s.State);
        Assert.DoesNotContain(_notices, n => n.Kind == NoticeKind.CloudAppClosed);
    }

    [Fact]
    public void V1_cloud_folder_named_without_underscores_is_found_and_remembered()
    {
        var legacy = Path.Combine(MirrorDrive, "InterfaceSync", "forever", "WTF-Account", "PLAYER#1");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "macros-cache.txt"), "v1.1 forever settings");
        var s = Service(c => c.EnabledVersions["_retail_"] = false);
        s.Start();
        var forever = s.Workers.Single();
        Assert.Equal(Path.Combine(MirrorDrive, "InterfaceSync", "forever", "WTF-Account"), forever.Cloud.Account);
        Assert.Equal("forever", new SettingsStore(_fs, s.Paths.Data).Load().CloudFolderNames["_forever_"]);

        s.Poll();                                             // first sync: the v1.1 data wins
        Assert.Equal("v1.1 forever settings",
            File.ReadAllText(Path.Combine(_wow, "_forever_", "WTF", "Account", "PLAYER#1", "macros-cache.txt")));
        Assert.False(Directory.Exists(Path.Combine(MirrorDrive, "InterfaceSync", "_forever_")));
    }

    [Fact]
    public void When_both_folder_names_hold_settings_the_2_0_one_is_used_and_the_player_is_told()
    {
        foreach (var name in new[] { "forever", "_forever_" })
        {
            var dir = Path.Combine(MirrorDrive, "InterfaceSync", name, "WTF-Account");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "macros-cache.txt"), name);
        }
        var log = new MemoryLog();
        var paths = new AppPaths(_env.LocalAppData);
        var settings = new AppSettings { WowInstallOverride = _wow, SetupComplete = true };
        settings.EnabledVersions["_forever_"] = true;
        new SettingsStore(_fs, paths.Data).Save(settings);
        var s = new SyncService(_fs, new FakeRegistry(), _processes, _env, _clock, log, paths, "HomePC");
        s.Start();

        Assert.EndsWith(Path.Combine("_forever_", "WTF-Account"), s.Workers.Single().Cloud.Account);
        Assert.Contains(log.Lines, l => l.Level == LogLevel.Warning && l.Message.Contains("both") && l.Message.Contains("forever"));
    }

    [Fact]
    public void Every_detection_attempt_is_written_to_the_log()
    {
        Directory.CreateDirectory(MirrorDrive);
        var log = new MemoryLog();
        var paths = new AppPaths(_env.LocalAppData);
        new SettingsStore(_fs, paths.Data).Save(new AppSettings { WowInstallOverride = _wow, SetupComplete = true });
        var s = new SyncService(_fs, new FakeRegistry(), _processes, _env, _clock, log, paths, "HomePC");
        s.Start();

        Assert.Contains(log.Lines, l => l.Message.StartsWith("Cloud folder detection (Google Drive): ") && l.Message.Contains("registry"));
        Assert.Contains(log.Lines, l => l.Message.StartsWith("Cloud folder detection (Google Drive): ") && l.Message.Contains("root_preference_sqlite.db"));
        Assert.Contains(log.Lines, l => l.Message.StartsWith("Cloud folder detection (Google Drive): Mirrored folder: found"));
    }

    [Fact]
    public void New_pc_suggests_the_first_cloud_app_found_and_settings_from_earlier_builds_keep_google_drive()
    {
        Directory.CreateDirectory(Path.Combine(_env.UserProfile, "Dropbox"));
        var paths = new AppPaths(_env.LocalAppData);
        new SettingsStore(_fs, paths.Data).Save(new AppSettings { WowInstallOverride = _wow });
        var fresh = new SyncService(_fs, new FakeRegistry(), _processes, _env, _clock, new MemoryLog(), paths, "HomePC");
        fresh.Start();
        Assert.Equal(InterfaceSync.Core.Detection.CloudProvider.Dropbox, fresh.Drive!.Provider);
        Assert.Equal("Dropbox", fresh.ProviderName);

        Directory.CreateDirectory(MirrorDrive);
        var upgraded = Service();                     // SetupComplete, no provider recorded (earlier build)
        upgraded.Start();
        Assert.Equal(InterfaceSync.Core.Detection.CloudProvider.GoogleDrive, upgraded.Drive!.Provider);
        Assert.Equal(MirrorDrive, upgraded.Drive.MyDrivePath);
    }

    [Fact]
    public void Choosing_onedrive_syncs_into_the_onedrive_folder()
    {
        var oneDrive = Path.Combine(_env.UserProfile, "OneDrive");
        Directory.CreateDirectory(oneDrive);
        var s = Service(c => { c.CloudProvider = InterfaceSync.Core.Detection.CloudProvider.OneDrive; c.EnabledVersions["_retail_"] = false; });
        s.Start();
        s.Poll();
        Assert.True(File.Exists(Path.Combine(oneDrive, "InterfaceSync", "_forever_", "WTF-Account", "PLAYER#1", "macros-cache.txt")));
        Assert.Equal("OneDrive", s.Workers.Single().Cloud.ProviderName);
    }

    [Fact]
    public void Detection_is_logged_once_not_on_every_settings_save()
    {
        Directory.CreateDirectory(MirrorDrive);
        var log = new MemoryLog();
        var paths = new AppPaths(_env.LocalAppData);
        new SettingsStore(_fs, paths.Data).Save(new AppSettings { WowInstallOverride = _wow });
        var s = new SyncService(_fs, new FakeRegistry(), _processes, _env, _clock, log, paths, "HomePC");
        s.Start();
        s.SaveSettings(s.Settings);                 // setup saves settings a few times
        s.SaveSettings(s.Settings);
        s.Reload();

        Assert.Single(log.Lines, l => l.Message.StartsWith("Cloud folder detection (Google Drive): Mirrored folder: found"));
        Assert.Single(log.Lines, l => l.Message.StartsWith("World of Warcraft: "));
    }

    [Fact]
    public void Setup_choice_is_applied_once_and_then_forgotten()
    {
        Directory.CreateDirectory(MirrorDrive);
        var cloud = Path.Combine(MirrorDrive, "InterfaceSync", "_forever_", "WTF-Account", "PLAYER#1");
        Directory.CreateDirectory(cloud);
        File.WriteAllText(Path.Combine(cloud, "macros-cache.txt"), "already in the cloud");
        File.SetLastWriteTimeUtc(Path.Combine(cloud, "macros-cache.txt"), _clock.UtcNow.AddDays(1));   // cloud newer
        var s = Service(c =>
        {
            c.EnabledVersions["_retail_"] = false;
            c.FirstSyncChoices["_forever_"] = FirstSyncChoice.UseThisComputer;
        });
        s.Start();
        var preview = Assert.Single(s.PreviewFirstSync(), p => p.Version == "_forever_");
        Assert.True(preview.NeedsChoice);

        s.Poll();

        Assert.Equal("_forever_", File.ReadAllText(Path.Combine(cloud, "macros-cache.txt")));            // this PC's uploaded
        Assert.False(new SettingsStore(_fs, s.Paths.Data).Load().FirstSyncChoices.ContainsKey("_forever_"));
    }

    [Fact]
    public void Diagnostics_include_paths_versions_and_log_lines()
    {
        Directory.CreateDirectory(MirrorDrive);
        var s = Service();
        s.Start();
        s.Poll();
        var text = s.Diagnostics();
        Assert.Contains(_wow, text);
        Assert.Contains(MirrorDrive, text);
        Assert.Contains("_forever_: on", text);
        Assert.Contains("Last 200 log lines", text);
        Assert.Contains("pushed settings", text);
    }

    [Fact]
    public void A_copy_of_the_cloud_folder_is_pointed_out_once_and_can_be_hidden()
    {
        Directory.CreateDirectory(MirrorDrive);
        var service = Service();
        service.Start();
        service.Poll();
        Assert.Empty(service.Duplicates);

        Directory.CreateDirectory(Path.Combine(MirrorDrive, "InterfaceSync (1)", "_retail_", "WTF-Account"));
        File.WriteAllText(Path.Combine(MirrorDrive, "InterfaceSync (1)", "_retail_", "WTF-Account", "x.lua"), "x");
        _clock.Advance(SyncService.DuplicateCheckEvery);
        service.Poll();
        var copy = Assert.Single(service.Duplicates);
        Assert.Equal("InterfaceSync (1)", copy.Name);
        Assert.True(Directory.Exists(copy.Path));                                       // nothing moved or deleted

        service.HideDuplicate(copy);
        Assert.Empty(service.Duplicates);
        var again = new SyncService(_fs, new FakeRegistry(), _processes, _env, _clock, new MemoryLog(), new AppPaths(_env.LocalAppData), "HomePC");   // restart
        again.Start();
        Assert.Empty(again.Duplicates);
    }

    [Fact]
    public void A_timed_pause_ends_by_itself_and_an_open_ended_one_does_not()
    {
        Directory.CreateDirectory(MirrorDrive);
        var s = Service();
        s.Start();
        s.SetPaused(true, _clock.UtcNow.AddHours(1));
        s.Poll();
        Assert.Equal(OverallState.Paused, s.State);
        Assert.StartsWith("Paused until", s.StateText);

        PollAfter(s, TimeSpan.FromMinutes(61));
        Assert.False(s.Settings.Paused);
        Assert.Null(s.Settings.PausedUntilUtc);
        Assert.NotEqual(OverallState.Paused, s.State);

        s.SetPaused(true);
        PollAfter(s, TimeSpan.FromDays(3));
        Assert.True(s.Settings.Paused);
        Assert.Equal("Paused", s.StateText);
    }

    [Fact]
    public void Syncs_land_in_the_activity_timeline_and_the_computers_list()
    {
        Directory.CreateDirectory(MirrorDrive);
        var s = Service();
        s.Start();
        s.Poll();
        var activity = s.Activity.List();
        Assert.Equal(2, activity.Count(a => a.Kind == ActivityKind.Uploaded));
        var me = Assert.Single(s.Computers());
        Assert.True(me.IsThisComputer);
        Assert.Equal(2, me.Versions.Count);
    }

    [Fact]
    public void Whats_new_shows_once_after_an_update_but_not_on_a_new_install()
    {
        Directory.CreateDirectory(MirrorDrive);
        var fresh = Service(s => s.SetupComplete = false);
        Assert.Null(fresh.TakeWhatsNew());                       // new install: recorded, not shown

        var upgraded = Service();                                // set up by an earlier version, never saw these notes
        Assert.NotNull(upgraded.TakeWhatsNew());
        Assert.Null(upgraded.TakeWhatsNew());                    // only once
        Assert.Equal(ProductInfo.DisplayVersion, upgraded.Settings.LastSeenVersion);   // the full version: each beta has its own notes
    }

    [Fact]
    public void Report_a_problem_hides_paths_and_names()
    {
        Directory.CreateDirectory(MirrorDrive);
        var s = Service();
        s.Start();
        s.Poll();
        var text = s.RedactedDiagnostics();
        Assert.DoesNotContain(_root, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("HomePC", text);
        Assert.Contains("<this computer>", text);
        Assert.Contains("<World of Warcraft folder>", text);
    }

    [Fact]
    public void A_restore_can_be_undone_exactly()
    {
        Directory.CreateDirectory(MirrorDrive);
        var s = Service();
        s.Start();
        s.Poll();
        var w = s.Workers.Single(x => x.Version.FolderName == "_retail_");
        var file = Path.Combine(_wow, "_retail_", "WTF", "Account", "PLAYER#1", "macros-cache.txt");
        var snap = s.SaveSnapshot(w, "Old")!;
        _clock.Advance(TimeSpan.FromMinutes(1));
        File.WriteAllText(file, "new");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(file)!, "added.txt"), "only after");

        var (outcome, undo) = s.RestoreWithUndo(w, snap);
        Assert.True(outcome is SyncOutcome.Pushed or SyncOutcome.NothingToDo or SyncOutcome.Waiting, outcome.ToString());
        Assert.Equal("_retail_", File.ReadAllText(file));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(file)!, "added.txt")));

        Assert.NotNull(undo);
        s.Restore(w, undo!);
        Assert.Equal("new", File.ReadAllText(file));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(file)!, "added.txt")));
    }

    [Fact]
    public void The_service_reads_installed_addons_and_the_player_can_switch_the_rule_off()
    {
        Directory.CreateDirectory(MirrorDrive);
        var addOns = Path.Combine(_wow, "_retail_", "Interface", "AddOns");
        Directory.CreateDirectory(Path.Combine(addOns, "Details"));
        File.WriteAllText(Path.Combine(addOns, "Details", "Details.toc"), "x");
        var s = Service();
        s.Start();
        var retail = s.Workers.Single(w => w.Version.FolderName == "_retail_");
        var forever = s.Workers.Single(w => w.Version.FolderName == "_forever_");
        Assert.Equal(["Details"], retail.Rules.InstalledAddons);
        Assert.Null(forever.Rules.InstalledAddons);                                     // no AddOns folder: nothing left out

        var account = Path.Combine(_wow, "_retail_", "WTF", "Account", "PLAYER#1", "SavedVariables");
        Directory.CreateDirectory(account);
        File.WriteAllText(Path.Combine(account, "Gone.lua"), "old addon");
        File.WriteAllText(Path.Combine(account, "Details.lua"), "kept");
        var data = s.UninstalledAddonDataFor(retail);
        Assert.Equal(["Gone"], data.Addons);
        Assert.Equal(1, data.FileCount);

        s.SetLeaveOutUninstalledAddons(retail, false);
        Assert.Null(retail.Rules.InstalledAddons);
        Assert.False(s.LeavesOutUninstalledAddons("_retail_"));
        Assert.NotNull(s.CleanUpUninstalledAddons(retail).Problem);                      // not while they're synced
        s.SetLeaveOutUninstalledAddons(retail, true);
        var result = s.CleanUpUninstalledAddons(retail);
        Assert.Equal(["Gone"], result.Addons);
        Assert.False(File.Exists(Path.Combine(account, "Gone.lua")));
        Assert.True(File.Exists(Path.Combine(account, "Details.lua")));
    }
}
