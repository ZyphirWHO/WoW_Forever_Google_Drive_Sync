using System.Text.Json;
using InterfaceSync.Core.Abstractions;
using InterfaceSync.Core.Backup;
using InterfaceSync.Core.Detection;
using InterfaceSync.Core.Localization;
using InterfaceSync.Core.Logging;
using InterfaceSync.Core.Settings;
using InterfaceSync.Core.Sync;

namespace InterfaceSync.Core.Service;

/// <summary>Where InterfaceSync keeps its own files: %LOCALAPPDATA%\InterfaceSync.</summary>
public sealed class AppPaths
{
    public AppPaths(string localAppData)
    {
        Data = PathUtil.Join(localAppData, ProductInfo.Id);
        Logs = PathUtil.Join(Data, "Logs");
        Backups = PathUtil.Join(Data, "Backups");
        Temp = PathUtil.Join(Data, "Temp");
    }

    public string Data { get; }
    public string Logs { get; }
    public string Backups { get; }
    public string Temp { get; }
}

/// <summary>The tray icon's colour.</summary>
public enum OverallState { InSync, Syncing, Waiting, NeedsAttention, Paused }

public enum NoticeKind { Conflict, SyncFailed, DriveNotFound, WowNotFound, LogFailed, Downloaded, Uploaded, OlderSettings, KeptLatest, CloudAppClosed }

/// <summary>Something the player needs to act on (shown as a Windows notification).</summary>
public sealed record Notice(NoticeKind Kind, string Title, string Message);

/// <summary>After a game: its settings are being copied, the cloud app is sending them, or the cloud app isn't running.</summary>
public enum AfterGameStage { None, Copying, Sending, CloudAppClosed }

/// <summary>
/// Runs everything in one process: detection, one <see cref="VersionSync"/> per enabled game version,
/// and the 15-second poll. No UI here, so it can be tested without Windows.
/// </summary>
public sealed class SyncService
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

    /// <summary>At login the cloud app may start after InterfaceSync; don't alarm the player before this.</summary>
    public static readonly TimeSpan DriveMissingGrace = TimeSpan.FromMinutes(3);

    private readonly IFileSystem _fs;
    private readonly IRegistry _registry;
    private readonly IProcessList _processes;
    private readonly IUserEnvironment _env;
    private readonly IClock _clock;
    private readonly ILog _log;
    private readonly string _machineName;
    private readonly SyncTiming? _timing;
    private readonly SettingsStore _settingsStore;
    private readonly StateStore _states;
    private readonly BackupStore _backups;
    private readonly object _gate = new();
    private readonly HashSet<(string version, SyncStatus status)> _notified = [];
    private readonly HashSet<string> _folderNotesLogged = [];
    private string? _lastDetectionSummary;

    private List<VersionSync> _workers = [];
    private DateTime _startedUtc;
    private DateTime? _driveMissingSinceUtc;
    private bool _driveNoticeSent;
    private bool _logNoticeSent;

    public SyncService(IFileSystem fs, IRegistry registry, IProcessList processes, IUserEnvironment env,
        IClock clock, ILog log, AppPaths paths, string machineName, SyncTiming? timing = null)
    {
        _fs = fs;
        _registry = registry;
        _processes = processes;
        _env = env;
        _clock = clock;
        _log = log;
        Paths = paths;
        _machineName = machineName;
        _timing = timing;
        _settingsStore = new SettingsStore(fs, paths.Data);
        _states = new StateStore(fs, paths.Data);
        _backups = new BackupStore(fs, clock, paths.Backups);
        Activity = new ActivityStore(fs, paths.Data);
        Settings = _settingsStore.Load();
        Watcher = new GameWatcher(processes);
    }

    public AppPaths Paths { get; }
    public AppSettings Settings { get; private set; }
    public GameWatcher Watcher { get; }
    public BackupStore Backups => _backups;

    /// <summary>The activity timeline (uploads, downloads, restores, snapshots).</summary>
    public ActivityStore Activity { get; }
    public WowInstallDetection? Wow { get; private set; }
    public DriveDetectionResult? Drive { get; private set; }
    public IReadOnlyList<GameVersion> Versions { get; private set; } = [];
    /// <summary>The list is replaced as a whole, never changed in place, so reading it needs no lock (the windows read it during a sync).</summary>
    public IReadOnlyList<VersionSync> Workers => Volatile.Read(ref _workers);

    /// <summary>Copies of Interface Sync folders the cloud app made ("InterfaceSync (1)"), minus those the player hid.</summary>
    public IReadOnlyList<DuplicateFolder> Duplicates { get; private set; } = [];
    private DateTime _duplicatesCheckedUtc = DateTime.MinValue;
    private readonly HashSet<string> _duplicatesLogged = new(StringComparer.OrdinalIgnoreCase);
    public static readonly TimeSpan DuplicateCheckEvery = TimeSpan.FromMinutes(10);

    /// <summary>Looks for cloud-made duplicates now and then (it only lists folder names; nothing is changed).</summary>
    private void CheckDuplicates(bool now = false)
    {
        if (!now && _clock.UtcNow - _duplicatesCheckedUtc < DuplicateCheckEvery) return;
        _duplicatesCheckedUtc = _clock.UtcNow;
        if (Drive?.MyDrivePath is not { } root) { Duplicates = []; return; }
        var all = DuplicateFolders.Find(_fs, root);
        foreach (var d in all.Where(d => _duplicatesLogged.Add(d.Path)))
            _log.Warn($"{ProviderName} made a copy of an {ProductInfo.Name} folder: {d.Path} ({d.FileCount} files). " +
                      $"{ProductInfo.Name} doesn't use it and won't move or delete it.");
        Duplicates = all.Where(d => !Settings.HiddenDuplicates.Contains(d.Path, StringComparer.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>"Hide": the player has seen this copy; stop showing it (it stays in the log).</summary>
    public void HideDuplicate(DuplicateFolder d)
    {
        SavePreference(s => { if (!s.HiddenDuplicates.Contains(d.Path, StringComparer.OrdinalIgnoreCase)) s.HiddenDuplicates.Add(d.Path); });
        Duplicates = Duplicates.Where(x => !x.Path.Equals(d.Path, StringComparison.OrdinalIgnoreCase)).ToList();
        UpdateOverall();
    }

    public OverallState State { get; private set; } = OverallState.Waiting;
    public string StateText { get; private set; } = "Starting";

    /// <summary>Raised (on the polling thread) for things the player must act on. Each is raised once per occurrence.</summary>
    public event Action<Notice>? NoticeRaised;

    /// <summary>Raised after every poll and manual action, for the tray and status window to refresh.</summary>
    public event Action? Changed;

    // ------------------------------------------------------------------ lifecycle

    public void Start()
    {
        _startedUtc = _clock.UtcNow;
        _log.Info($"{ProductInfo.Name} {ProductInfo.DisplayVersion} started on {_machineName} as {_env.UserName}.");
        try
        {
            if (_backups.PruneAll() is > 0 and var removed)
                _log.Info($"Backups: kept the newest {BackupStore.KeepPerVersion} per game version and removed {removed} older one{(removed == 1 ? "" : "s")}.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.Warn($"Couldn't tidy old backups: {e.Message}"); }
        // Installers downloaded by the updater have done their job once the app runs again.
        var updates = PathUtil.Join(Paths.Data, "Updates");
        try { if (_fs.DirectoryExists(updates)) _fs.DeleteDirectory(updates); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // still in use: next start
        lock (_gate)
        {
            Redetect(reason: null);
            CheckDuplicates(now: true);
        }
        UpdateOverall();
    }

    /// <summary>Re-reads detection and rebuilds the workers (also called after the player changes settings).</summary>
    public void Reload()
    {
        lock (_gate)
        {
            Settings = _settingsStore.Load();
            Redetect(reason: null);
        }
        UpdateOverall();
    }

    public void SaveSettings(AppSettings settings)
    {
        _settingsStore.Save(settings);
        Reload();
    }

    // ------------------------------------------------------------------ polling

    /// <summary>One poll: follow moved folders, then run every enabled version's sync rules.</summary>
    public void Poll()
    {
        lock (_gate)
        {
            if (PathsMissing(out var what)) Redetect(reason: what);
            if (Settings.Paused && Settings.PausedUntilUtc is { } until && _clock.UtcNow >= until)
            {
                Settings.Paused = false;
                Settings.PausedUntilUtc = null;
                TrySaveSettings();
                _log.Info("Syncing resumed (the pause you set has ended).");
            }
            CheckDriveNotice();
            CheckCloudApp();
            ApplyRules();   // addons installed or removed since the last look (read at most once a minute)
            bool movedAway = CheckMovedAway();
            foreach (var w in movedAway ? [] : _workers)
            {
                w.Paused = Settings.Paused;
                w.Tick();
                NotifyFor(w);
            }
            NoticeHeldUploads();
            ApplyFirstSyncChoices();
            CheckDuplicates();
        }
        CheckLog();
        UpdateOverall();
    }

    /// <summary>
    /// Settings the game wrote as it closed still have to be uploaded: shutting down now would leave them behind.
    /// </summary>
    public bool UploadDue => Volatile.Read(ref _workers).Any(w => w.UploadDue);

    /// <summary>A game is running or just closed: the app checks every couple of seconds instead of every 15.</summary>
    public bool WatchClosely => Volatile.Read(ref _workers).Any(w => w.WatchClosely);

    /// <summary>
    /// How long the cloud app gets to send an upload on. No cloud app tells other programs when it's done, so this is
    /// time, not proof: Google Drive took 8 to 44 seconds for the real uploads of December 2026.
    /// </summary>
    public static readonly TimeSpan CloudSendTime = TimeSpan.FromMinutes(1);

    /// <summary>Settings were just copied to the cloud folder and the cloud app is still sending them on.</summary>
    public bool CloudSending => ClosedCloudApp == null && Volatile.Read(ref _workers).Any(w => JustNow(w.State.LastPushUtc));

    /// <summary>Shutting down now could leave settings behind: a game is open or just closed, or an upload isn't done.</summary>
    public bool ShutdownCouldLoseSettings => UploadDue || WatchClosely || CloudSending;

    /// <summary>Where the settings of the game just played are on their way to the cloud.</summary>
    public AfterGameStage AfterGame
    {
        get
        {
            var workers = Volatile.Read(ref _workers);
            if (workers.Any(w => w.AfterGameUploadDue))
                return workers.Any(w => w.AfterGameUploadDue && w.HeldByCloudApp) ? AfterGameStage.CloudAppClosed : AfterGameStage.Copying;
            if (_gameClosing && workers.Any(w => w.Status == SyncStatus.GameRunning && !w.Paused && w.State.Conflict == null))
                return ClosedCloudApp != null ? AfterGameStage.CloudAppClosed : AfterGameStage.Copying;
            return ClosedCloudApp == null && workers.Any(w => JustNow(w.UploadedAfterGameUtc)) ? AfterGameStage.Sending : AfterGameStage.None;
        }
    }

    private volatile bool _gameClosing;

    /// <summary>
    /// The game's window is gone while its program still finishes saving (or it ended since the last look), so the player
    /// can be told at once. Nothing is copied until the program has really ended.
    /// </summary>
    public bool GameClosing
    {
        get => _gameClosing;
        set
        {
            if (_gameClosing == value) return;
            _gameClosing = value;
            try { Changed?.Invoke(); } catch (Exception e) { _log.Warn($"Status refresh failed: {e.Message}"); }
        }
    }

    /// <summary>The programs of the synced game versions that are running now.</summary>
    public IReadOnlyList<int> RunningGames()
    {
        var workers = Volatile.Read(ref _workers);
        if (!workers.Any(w => w.Status == SyncStatus.GameRunning)) return [];
        return Watcher.Snapshot().Where(p => workers.Any(w => GameWatcher.IsRunning(w.Version, [p]))).Select(p => p.Id).ToList();
    }

    private bool JustNow(DateTime? utc) => utc is { } at && _clock.UtcNow - at is var ago && ago >= TimeSpan.Zero && ago < CloudSendTime;

    /// <summary>How long until the next check.</summary>
    public TimeSpan NextPollIn => WatchClosely || CloudSending ? FastPollInterval : PollInterval;

    public static readonly TimeSpan FastPollInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The computer is shutting down (or the app is quitting): uploads what a closed game left behind now, waiting at
    /// most <paramref name="wait"/>. True when nothing is left to upload.
    /// </summary>
    public bool FinishUploads(TimeSpan wait)
    {
        var until = _clock.UtcNow + wait;
        bool done = true;
        if (!Monitor.TryEnter(_gate, wait)) return !UploadDue;
        try
        {
            CheckCloudApp();
            foreach (var w in _workers)
            {
                var left = until - _clock.UtcNow;
                done &= w.FinishUpload(left > TimeSpan.Zero ? left : TimeSpan.Zero);
            }
        }
        finally { Monitor.Exit(_gate); }
        UpdateOverall();
        return done;
    }

    private void OnStartedOnOlderSettings(VersionSync w, string other) =>
        Raise(new Notice(NoticeKind.OlderSettings, L.F("{0}: quit the game to get your newer settings", w.Version.Key),
            L.F("Newer settings from {0} hadn't been copied in yet when the game started. Quit within 5 minutes and they're copied in; this computer's are backed up.", other)));

    private void OnKeptLatestSession(VersionSync w, KeptLatest kept) =>
        Raise(new Notice(NoticeKind.KeptLatest, L.F("{0}: kept your latest settings", w.Version.Key), kept.KeptThisComputer
            ? L.F("Settings changed on {0} after {1}'s, so {0}'s were kept. {1}'s are in Backups if you need them.", kept.ThisComputer, kept.OtherComputer)
            : L.F("Settings changed on {0} after this computer's, so {0}'s were kept. This computer's are in Backups if you need them.", kept.OtherComputer)));

    /// <summary>The computer is shutting down: <see cref="FinishUploads"/>, then the cloud app's time to send them on.</summary>
    public bool FinishBeforeShutdown(TimeSpan wait, Action<TimeSpan> sleep)
    {
        var step = TimeSpan.FromMilliseconds(500);
        // Quit, but still saving: what it writes last is wanted too.
        for (var left = wait; left > TimeSpan.Zero && GameClosing && RunningGames().Count > 0; left -= step) sleep(step);
        bool done = FinishUploads(wait);
        for (var left = CloudSendTime; left > TimeSpan.Zero && CloudSending; left -= step) sleep(step);
        return done;
    }

    private void OnUploadedAfterGame(VersionSync w) =>
        Raise(new Notice(NoticeKind.Uploaded, L.T("Your settings are uploaded"),
            L.F("{0}: safe to shut down once {1} has finished uploading (usually a few seconds).", w.Version.Key, ProviderName)));

    public void SyncNow()
    {
        lock (_gate)
        {
            if (PathsMissing(out var what)) Redetect(reason: what);
            CheckCloudApp();
            bool movedAway = CheckMovedAway();
            foreach (var w in movedAway ? [] : _workers)
            {
                w.SyncNow();
                NotifyFor(w);
            }
            NoticeHeldUploads();
        }
        UpdateOverall();
    }

    /// <summary>Syncs one version now (used by the setup window to show each version's first sync).</summary>
    public SyncOutcome SyncNow(VersionSync worker)
    {
        SyncOutcome outcome;
        lock (_gate)
        {
            CheckCloudApp();
            outcome = worker.SyncNow();
            NotifyFor(worker);
            ApplyFirstSyncChoices();
        }
        UpdateOverall();
        return outcome;
    }

    /// <summary>Pauses syncing until <paramref name="untilUtc"/> (null: until resumed), or resumes it.</summary>
    public void SetPaused(bool paused, DateTime? untilUtc = null)
    {
        lock (_gate)
        {
            Settings.Paused = paused;
            Settings.PausedUntilUtc = paused ? untilUtc : null;
            _settingsStore.Save(Settings);
            foreach (var w in _workers) w.Paused = paused;
        }
        _log.Info(!paused ? "Syncing resumed."
            : untilUtc is { } u ? $"Syncing paused until {u.ToLocalTime():g}." : "Syncing paused until you resume it.");
        UpdateOverall();
    }

    /// <summary>Saves a preference that needs no re-detection (update checks and the like).</summary>
    public void SavePreference(Action<AppSettings> change)
    {
        lock (_gate)
        {
            change(Settings);
            _settingsStore.Save(Settings);
        }
    }

    /// <summary>Saves the window colour choice (the windows apply it themselves).</summary>
    public void SetTheme(AppTheme theme)
    {
        lock (_gate)
        {
            if (Settings.Theme == theme) return;
            Settings.Theme = theme;
            _settingsStore.Save(Settings);
        }
        _log.Info($"Appearance set to {ThemePalette.Describe(theme)}.");
    }

    public SyncOutcome Resolve(VersionSync worker, KeepChoice keep)
    {
        SyncOutcome outcome;
        lock (_gate)
        {
            outcome = worker.ResolveConflict(keep);
            _notified.RemoveWhere(n => n.version == worker.Version.FolderName);
        }
        UpdateOverall();
        return outcome;
    }

/// <summary>
    /// Restores a backup after saving a whole copy of the current settings, so the restore can be undone exactly
    /// (restore the returned copy). The copy is null when there was nothing to save.
    /// </summary>
    public (SyncOutcome Outcome, BackupInfo? Undo) RestoreWithUndo(VersionSync worker, BackupInfo backup)
    {
        BackupInfo? undo = null;
        try
        {
            lock (_gate) undo = _backups.Create(worker.Version.FolderName, worker.Version.AccountPath, "before-restore");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"{worker.Version.FolderName}: couldn't save a copy before restoring ({e.Message}); restoring without undo.");
        }
        return (Restore(worker, backup), undo);
    }

    public SyncOutcome Restore(VersionSync worker, BackupInfo backup)
    {
        SyncOutcome outcome;
        lock (_gate) outcome = worker.RestoreBackup(backup);
        UpdateOverall();
        return outcome;
    }

    // ------------------------------------------------------------------ setup: first-sync choices

    /// <summary>
    /// What each switched-on version's first sync would find (reads only), so setup can show the player a
    /// choice where the cloud already has settings. Versions not switched on are previewed too, as if they were.
    /// </summary>
    public IReadOnlyList<FirstSyncPreview> PreviewFirstSync()
    {
        lock (_gate)
        {
            if (Drive?.MyDrivePath is not { } myDrive) return [];
            var result = new List<FirstSyncPreview>();
            foreach (var v in Versions.Where(v => v.CanEnable))
            {
                var worker = _workers.FirstOrDefault(w => PathUtil.SamePath(w.Version.FolderPath, v.FolderPath))
                             ?? new VersionSync(v, new CloudLayout(myDrive, CloudLayout.ResolveFolderName(_fs, myDrive, v.FolderName, Settings, out _, out _), Drive.Provider),
                                 _fs, _clock, _backups, _states, _log, _machineName, () => Watcher.IsRunning(v), _timing);
                result.Add(worker.Preview());
            }
            return result;
        }
    }

    private void ApplyFirstSyncChoices()
    {
        bool changed = false;
        foreach (var w in _workers)
        {
            if (Settings.FirstSyncChoices.TryGetValue(w.Version.FolderName, out var choice))
            {
                if (w.State.Joined) { Settings.FirstSyncChoices.Remove(w.Version.FolderName); changed = true; } // done
                else w.FirstSyncChoice = choice;
            }
        }
        if (changed) TrySaveSettings();
    }

    // ------------------------------------------------------------------ changing cloud app

    private MovedMarker? _movedAway;
    private bool _movedNoticeSent;

    /// <summary>True (and nothing syncs) when this PC's cloud folder says its data moved to another app.</summary>
    private bool CheckMovedAway()
    {
        _movedAway = Drive?.MyDrivePath is { } root
            ? MovedMarker.TryRead(_fs, PathUtil.Join(root, CloudLayout.AppFolderName))
            : null;
        if (_movedAway == null) { _movedNoticeSent = false; return false; }
        if (!_movedNoticeSent)
        {
            _movedNoticeSent = true;
            var text = MovedAwayText(_movedAway);
            _log.Warn(text + " Nothing is synced here until this PC is switched too.");
            Raise(new Notice(NoticeKind.SyncFailed, $"Your settings moved to {_movedAway.Provider.DisplayName()}", text));
        }
        return true;
    }

    private string MovedAwayText(MovedMarker m) =>
        $"The settings in {ProviderName} were moved to {m.Provider.DisplayName()}" +
        (m.MovedBy.Length > 0 ? $" by {m.MovedBy} on {m.MovedAtUtc.ToLocalTime():g}" : "") +
        $". Switch this PC too: status window → Change cloud folder → {m.Provider.DisplayName()}.";

    /// <summary>
    /// Moves this PC (and the cloud data) to another cloud app. Pending changes are pushed first; the old
    /// cloud copy is backed up; the data is copied to the new app; a marker in the old folder stops every
    /// PC still using it. If the new app already has the settings (another PC moved first), this PC simply
    /// joins it with the normal first-sync rule. Never leaves two apps in use at once.
    /// </summary>
    public ProviderChangeResult ChangeProvider(CloudProvider target, string? folderOverride, bool keepOnDevice)
    {
        string message;
        lock (_gate)
        {
            var targetApp = CloudProviderCatalog.Create(target, _fs, _registry, _env, Paths.Temp);
            var found = targetApp.Detect(folderOverride);
            if (found.MyDrivePath is not { } newRoot)
                return new(false, $"{targetApp.DisplayName} was not found on this PC. Install and sign in to it first, or choose its folder.");
            var oldRoot = Drive?.MyDrivePath;
            if (oldRoot != null && PathUtil.SamePath(oldRoot, newRoot))
                return new(false, $"{ProductInfo.Name} already uses {newRoot}.");

            foreach (var w in _workers)
                if (Watcher.IsRunning(w.Version)) return new(false, $"Close {w.Version.FolderName} first.");
            if (oldRoot != null && _movedAway == null)
            {
                foreach (var w in _workers)
                {
                    var o = w.SyncNow();
                    if (o is SyncOutcome.Conflict or SyncOutcome.Refused or SyncOutcome.Failed || w.State.PendingPush)
                        return new(false, $"{w.Version.FolderName}: {w.StatusText}. Sort that out first, then change the cloud folder.");
                }
            }

            var newAppFolder = PathUtil.Join(newRoot, CloudLayout.AppFolderName);
            var oldAppFolder = oldRoot != null ? PathUtil.Join(oldRoot, CloudLayout.AppFolderName) : null;

            bool targetHasData = FolderScanner.AllFiles(_fs, newAppFolder).Count > 0;
            var staleMarker = MovedMarker.TryRead(_fs, newAppFolder);
            if (targetHasData && staleMarker == null)
            {
                message = $"{targetApp.DisplayName} already has {ProductInfo.Name} settings (another PC moved there first). " +
                          "This PC now uses them: if they differ from this PC's, they replace this PC's after a backup.";
            }
            else if (oldAppFolder == null || _movedAway != null || FolderScanner.AllFiles(_fs, oldAppFolder).Count == 0)
            {
                message = $"Switched to {targetApp.DisplayName}. There were no settings to move.";
            }
            else
            {
                // Back up both copies first (the target may hold an old copy left by an earlier move away from it).
                if (staleMarker != null)
                    foreach (var v in _fs.EnumerateDirectories(newAppFolder))
                        _backups.Create(PathUtil.Name(v), v, "cloud-before-provider-move-old-copy");
                foreach (var v in _fs.EnumerateDirectories(oldAppFolder))
                    _backups.Create(PathUtil.Name(v), v, "cloud-before-provider-move");

                // Copy files only, and only each version's settings and commit file. Folders in a cloud app's folder
                // are never renamed, moved or deleted; an out-of-date file left over in the target is removed, not its folder.
                int count = 0;
                foreach (var oldVersion in _fs.EnumerateDirectories(oldAppFolder).Where(d => !_fs.IsReparsePoint(d)))
                {
                    var version = PathUtil.Name(oldVersion);
                    var source = new CloudLayout(oldRoot, version, Drive?.Provider ?? CloudProvider.GoogleDrive);
                    var dest = new CloudLayout(newRoot, version, target);
                    if (!dest.IsSafeWriteTarget(out var why))
                        return new(false, $"Refused to write to {dest.Account}: {why}. Nothing was switched.");

                    var files = FolderScanner.AllFiles(_fs, source.Account);
                    TreeCopy.CopyFiles(_fs, source.Account, dest.Account, files);
                    foreach (var f in files)
                        if (_fs.GetFileInfo(PathUtil.FromRelative(dest.Account, f.RelativePath)).Size != f.Size)
                            return new(false, $"Copying to {targetApp.DisplayName} failed ({version}\\{f.RelativePath}). Nothing was switched; the original is untouched.");
                    var keep = new HashSet<string>(files.Select(f => f.RelativePath), StringComparer.OrdinalIgnoreCase);
                    foreach (var extra in FolderScanner.AllFiles(_fs, dest.Account).Where(f => !keep.Contains(f.RelativePath)))
                        _fs.DeleteFile(PathUtil.FromRelative(dest.Account, extra.RelativePath));
                    foreach (var commit in new[] { source.CommitFile, source.LegacyCommitFile })
                        if (_fs.FileExists(commit)) { _fs.CopyFile(commit, dest.CommitFile); break; }
                    count += files.Count;
                }
                if (staleMarker != null) _fs.DeleteFile(MovedMarker.PathIn(newAppFolder));

                _fs.WriteAllText(MovedMarker.PathIn(oldAppFolder), JsonSerializer.Serialize(
                    new MovedMarker { Provider = target, MovedBy = _machineName, MovedAtUtc = _clock.UtcNow }, Json.Options));
                message = $"Moved {count} files from {oldAppFolder} to {newAppFolder} (the old copy was backed up and left in place, " +
                          $"marked as moved, so other PCs stop syncing there until they switch too).";
            }

            if (keepOnDevice && targetApp.CanPinFolder)
            {
                targetApp.PinFolder(_fs, newAppFolder);
                message += $" {newAppFolder} is set to always stay on this device.";
            }

            Settings.CloudProvider = target;
            Settings.DriveOverride = folderOverride;
            _settingsStore.Save(Settings);
            _log.Info(message);
            Settings = _settingsStore.Load();
            Redetect(reason: null);
            _movedAway = null;
            _movedNoticeSent = false;
        }
        UpdateOverall();
        return new(true, message);
    }

    /// <summary>Whether the chosen app lets Interface Sync mark its folder "always keep on this device" (OneDrive).</summary>
    public bool CanKeepOnDevice =>
        Drive is { Found: true } d && CloudProviderCatalog.Create(d.Provider, _fs, _registry, _env, Paths.Temp).CanPinFolder;

    /// <summary>Marks the cloud app's Interface Sync folder "always keep on this device". Only on the player's OK.</summary>
    public string? KeepCloudFolderOnDevice()
    {
        if (Drive is not { Found: true } d) return null;
        var app = CloudProviderCatalog.Create(d.Provider, _fs, _registry, _env, Paths.Temp);
        if (!app.CanPinFolder) return null;
        var folder = PathUtil.Join(d.MyDrivePath!, CloudLayout.AppFolderName);
        app.PinFolder(_fs, folder);
        _log.Info($"{folder} is set to always stay on this device ({app.DisplayName}).");
        return folder;
    }

    // ------------------------------------------------------------------ detection

    private bool PathsMissing(out string what)
    {
        what = "";
        if (Drive?.MyDrivePath is { } d && !_fs.DirectoryExists(d)) { what = $"{ProviderName} folder {d} is gone"; return true; }
        if (Drive is { Found: false }) { what = $"{ProviderName} not found yet"; return true; }
        if (Wow is { Found: true } && Wow.Installs.Any(i => !_fs.DirectoryExists(i.Root))) { what = "a WoW folder is gone"; return true; }
        if (Wow is { Found: false }) { what = "WoW not found yet"; return true; }
        return false;
    }

    private void Redetect(string? reason)
    {
        var oldDrive = Drive?.MyDrivePath;
        var oldWow = Wow?.PrimaryRoot;

        var wowDetector = new WowDetector(_fs, _registry, _env, Paths.Temp);
        Wow = wowDetector.DetectInstalls(Settings.WowInstallOverride);
        Drive = CloudDetector.Detect(EffectiveProvider(), _fs, _registry, _env, Paths.Temp, Settings.DriveOverride);
        Versions = Wow.Found ? wowDetector.ScanVersions(Wow) : [];

        // Log detection only when its result changed (setup saving settings re-runs it several times).
        var summary = string.Join("\n", Wow.Attempts.Concat(Drive.Attempts).Append(DescribeVersions()).Append(Drive.Provider.ToString()));
        bool quiet = summary == _lastDetectionSummary
                     || (reason != null && Drive.MyDrivePath == oldDrive && Wow.PrimaryRoot == oldWow);
        _lastDetectionSummary = summary;
        if (!quiet)
        {
            foreach (var a in Wow.Attempts) _log.Info($"WoW detection: {a}");
            foreach (var a in Drive.Attempts) _log.Info($"Cloud folder detection ({ProviderName}): {a}");
            _log.Info(Wow.Found
                ? $"World of Warcraft: {string.Join("; ", Wow.Installs.Select(i => i.Root))} (from {Wow.Source}). Versions: {DescribeVersions()}"
                : "World of Warcraft was not found. Choose its folder in the status window.");
            _log.Info(Drive.Found
                ? $"{ProviderName}: {Drive.MyDrivePath} ({DescribeDrive()})."
                : $"{ProviderName} was not found. Is the {ProviderName} app running and signed in?");
            if (oldDrive != null && Drive.MyDrivePath != null && !PathUtil.SamePath(oldDrive, Drive.MyDrivePath))
                _log.Warn($"The cloud folder moved from {oldDrive} to {Drive.MyDrivePath}. Following it.");
            if (Drive.Mode == DriveMode.Streaming || (Drive.Found && Drive.Provider != CloudProvider.GoogleDrive))
                _log.Info($"{ProviderName} may keep files online-only. {Drive.Provider.KeepOfflineHint(_env.Os)}");
        }

        if (Drive.MyDrivePath is { } root)
        {
            try { CloudFolderMigration.Run(_fs, root, _backups, _log); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Versions = []; // don't sync into a half-renamed layout; the next poll retries
            }
        }

        Settings.LastDetectedWowInstall = Wow.PrimaryRoot;
        Settings.LastDetectedDrive = Drive.MyDrivePath;
        TrySaveSettings();
        BuildWorkers();
    }

    public string ProviderName => (Drive?.Provider ?? EffectiveProvider()).DisplayName();

    /// <summary>
    /// The chosen cloud app. Settings from builds before the choice existed (setup done, nothing chosen)
    /// keep Google Drive; on a new PC, the first app found (Google Drive, OneDrive, Dropbox, iCloud Drive) is suggested.
    /// </summary>
    public CloudProvider EffectiveProvider()
    {
        if (Settings.CloudProvider is { } chosen) return chosen;
        if (Settings.SetupComplete) return CloudProvider.GoogleDrive;
        foreach (var p in CloudProviders.All)
            if (CloudDetector.Detect(p, _fs, _registry, _env, Paths.Temp, null).Found) return p;
        return CloudProvider.GoogleDrive;
    }

    /// <summary>What each supported cloud app's detection finds on this PC (for the setup window's choice).</summary>
    public IReadOnlyDictionary<CloudProvider, DriveDetectionResult> DetectAllProviders() =>
        CloudProviders.All.ToDictionary(p => p,
            p => CloudDetector.Detect(p, _fs, _registry, _env, Paths.Temp, p == EffectiveProvider() ? Settings.DriveOverride : null));

    /// <summary>"files streamed, from Google Drive's own settings" — plain words instead of enum names.</summary>
    private string DescribeDrive()
    {
        var mode = Drive?.Mode switch
        {
            DriveMode.Streaming => "files streamed on demand",
            DriveMode.Mirror => "files mirrored",
            _ => null,
        };
        var source = Drive?.Source switch
        {
            DetectionSource.UserOverride => "the folder you chose",
            DetectionSource.DriveFsSettings => $"{ProviderName}'s own settings",
            DetectionSource.Probe or DetectionSource.CommonLocation => "the usual location",
            var other => other?.ToString() ?? "unknown",
        };
        return mode == null ? $"from {source}" : $"{mode}, from {source}";
    }

    private string DescribeVersions() => Versions.Count == 0
        ? "none"
        : string.Join(", ", Versions.Select(v =>
            $"{v.FolderName}{(v.ClientVersion != null ? " " + v.ClientVersion : "")}{(v.CanEnable ? "" : " (not launched yet)")}{(IsEnabled(v) ? " [on]" : "")}"));

    public bool IsEnabled(GameVersion v) =>
        v.CanEnable && Settings.EnabledVersions.TryGetValue(v.FolderName, out var on) && on;

    private void BuildWorkers()
    {
        var workers = new List<VersionSync>();
        if (Drive?.MyDrivePath is { } myDrive)
        {
            foreach (var v in Versions.Where(IsEnabled))
            {
                var existing = _workers.FirstOrDefault(w =>
                    PathUtil.SamePath(w.Version.FolderPath, v.FolderPath) && PathUtil.SamePath(w.Cloud.MyDrive, myDrive));
                if (existing != null) { workers.Add(existing); continue; }

                var version = v;
                var folderName = CloudLayout.ResolveFolderName(_fs, myDrive, v.FolderName, Settings, out var adopted, out var note);
                if (adopted != null)
                {
                    Settings.CloudFolderNames[v.FolderName] = adopted;
                    TrySaveSettings();
                }
                if (note != null && _folderNotesLogged.Add(note)) _log.Warn(note);
                var cloud = new CloudLayout(myDrive, folderName, Drive.Provider);
                var worker = new VersionSync(version, cloud, _fs, _clock, _backups, _states, _log, _machineName,
                    () => Watcher.IsRunning(version), _timing) { Paused = Settings.Paused };
                worker.Activity += OnActivity;
                worker.GameStarted += OnGameStarted;
                worker.UploadedAfterGame += OnUploadedAfterGame;
                worker.StartedOnOlderSettings += OnStartedOnOlderSettings;
                worker.KeptLatestSession += OnKeptLatestSession;
                worker.ProgressChanged += _ => UpdateOverall();
                workers.Add(worker);
            }
        }
        Volatile.Write(ref _workers, workers);
        foreach (var w in workers) w.Rules = EffectiveRules(w, fresh: true);
        foreach (var w in workers)
            w.NoteClientVersion(Versions.FirstOrDefault(v => PathUtil.SamePath(v.FolderPath, w.Version.FolderPath))?.ClientVersion);
        ApplyFirstSyncChoices();
    }

    private void OnActivity(ActivityEntry entry)
    {
        Activity.Add(entry);
        if (entry.Kind == ActivityKind.Downloaded)
            Raise(new Notice(NoticeKind.Downloaded, $"{entry.Version.Trim('_')}: settings downloaded",
                entry.Headline + "."));
    }

    /// <summary>Whether a notice is shown as a pop-up at the player's notification setting.</summary>
    public static bool ShouldShow(NoticeKind kind, NotificationLevel level) => level switch
    {
        NotificationLevel.Off => false,
        NotificationLevel.Important => kind != NoticeKind.Downloaded,
        _ => true,
    };

    /// <summary>The game just started: read Battle.net's version again, so an update is noticed before it runs.</summary>
    private void OnGameStarted(VersionSync worker)
    {
        NoticeCloudAppClosed();
        try
        {
            var detector = new WowDetector(_fs, _registry, _env, Paths.Temp);
            var installs = detector.DetectInstalls(Settings.WowInstallOverride);
            var fresh = installs.Found ? detector.ScanVersions(installs) : [];
            worker.NoteClientVersion(fresh.FirstOrDefault(v => PathUtil.SamePath(v.FolderPath, worker.Version.FolderPath))?.ClientVersion);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // ------------------------------------------------------------------ choose what syncs

    /// <summary>The player's own choices for a game version (characters and addons unticked).</summary>
    public SyncRules RulesFor(string versionFolder) =>
        Settings.SyncRules.TryGetValue(versionFolder, out var r) && r != null ? r.ChoicesOnly() : SyncRules.None;

    /// <summary>Whether the settings of addons that aren't installed on this computer are left out (the default).</summary>
    public bool LeavesOutUninstalledAddons(string versionFolder) =>
        !(Settings.SyncUninstalledAddons.TryGetValue(versionFolder, out var sync) && sync);

    private readonly Dictionary<string, (DateTime ReadUtc, List<string>? Names)> _installedAddons = new(StringComparer.OrdinalIgnoreCase);
    public static readonly TimeSpan InstalledAddonsCheckEvery = TimeSpan.FromMinutes(1);

    /// <summary>The addons installed for a game version (read at most once a minute), or null when unknown.</summary>
    public IReadOnlyList<string>? InstalledAddonsFor(GameVersion version, bool fresh = false)
    {
        var now = _clock.UtcNow;
        if (fresh || !_installedAddons.TryGetValue(version.FolderPath, out var cached) || now - cached.ReadUtc >= InstalledAddonsCheckEvery)
        {
            cached = (now, InstalledAddons.Read(_fs, version.AddOnsPath));
            _installedAddons[version.FolderPath] = cached;
        }
        return cached.Names;
    }

    /// <summary>The rules a worker syncs with: the player's choices, plus addons that aren't installed here.</summary>
    public SyncRules EffectiveRules(VersionSync worker, bool fresh = false)
    {
        var rules = RulesFor(worker.Version.FolderName);
        if (LeavesOutUninstalledAddons(worker.Version.FolderName) && InstalledAddonsFor(worker.Version, fresh) is { } installed)
            rules.InstalledAddons = installed.ToList();
        return rules;
    }

    private void ApplyRules(bool fresh = false)
    {
        foreach (var w in Workers) w.Rules = EffectiveRules(w, fresh);
    }

    /// <summary>Saves what this computer leaves out for a game version; the next sync applies it.</summary>
    public void SetRules(VersionSync worker, SyncRules rules)
    {
        var choices = rules.ChoicesOnly();
        lock (_gate)
        {
            if (choices.IsEmpty) Settings.SyncRules.Remove(worker.Version.FolderName);
            else Settings.SyncRules[worker.Version.FolderName] = choices;
            TrySaveSettings();
            worker.Rules = EffectiveRules(worker, fresh: true);
        }
        _log.Info($"{worker.Version.FolderName}: {choices.Describe() ?? "everything syncs on this computer"}" +
                  (choices.IsEmpty ? "." : $" (characters: {string.Join(", ", choices.Characters.DefaultIfEmpty("none"))}; addons: {string.Join(", ", choices.Addons.DefaultIfEmpty("none"))})."));
        UpdateOverall();
    }

    /// <summary>Leave out (the default) or sync the settings of addons that aren't installed on this computer.</summary>
    public void SetLeaveOutUninstalledAddons(VersionSync worker, bool leaveOut)
    {
        lock (_gate)
        {
            if (leaveOut) Settings.SyncUninstalledAddons.Remove(worker.Version.FolderName);
            else Settings.SyncUninstalledAddons[worker.Version.FolderName] = true;
            TrySaveSettings();
            worker.Rules = EffectiveRules(worker, fresh: true);
        }
        _log.Info($"{worker.Version.FolderName}: settings of addons that aren't installed on this computer are {(leaveOut ? "left out" : "synced")}.");
        UpdateOverall();
    }

    /// <summary>The characters and addons a game version has, on this computer and in the cloud.</summary>
    public SyncChoices ChoicesFor(VersionSync worker)
    {
        var paths = FolderScanner.Scan(_fs, worker.Version.AccountPath).Manifest.Entries.Select(e => e.RelativePath)
            .Concat(FolderScanner.Scan(_fs, worker.Cloud.Account).Manifest.Entries.Select(e => e.RelativePath));
        return SyncChoices.From(paths) with { Installed = InstalledAddonsFor(worker.Version, fresh: true) };
    }

    /// <summary>Settings files on this computer that belong to addons that aren't installed (left out of syncing).</summary>
    public UninstalledAddonData UninstalledAddonDataFor(VersionSync worker)
    {
        var installed = InstalledAddonsFor(worker.Version, fresh: true);
        if (installed == null) return UninstalledAddonData.None;
        var set = new HashSet<string>(installed, StringComparer.OrdinalIgnoreCase);
        var files = FolderScanner.Scan(_fs, worker.Version.AccountPath).Manifest.Entries
            .Where(e => SettingsItem.Parse(e.RelativePath).Addon is { } a && !set.Contains(a)).ToList();
        var addons = files.Select(e => SettingsItem.Parse(e.RelativePath).Addon!).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
        return new UninstalledAddonData(addons, files.Count, files.Sum(e => e.Size));
    }

    /// <summary>
    /// Removes this computer's settings files of addons that aren't installed (after backing them up, so the returned
    /// backup undoes it). The cloud copies are left alone: another computer may use those addons.
    /// </summary>
    public CleanUpResult CleanUpUninstalledAddons(VersionSync worker)
    {
        CleanUpResult result;
        lock (_gate)
        {
            worker.Rules = EffectiveRules(worker, fresh: true);
            result = worker.RemoveUninstalledAddonSettings();
        }
        UpdateOverall();
        return result;
    }

    // ------------------------------------------------------------------ snapshots and computers

    public BackupInfo? SaveSnapshot(VersionSync worker, string name)
    {
        BackupInfo? snap;
        lock (_gate) snap = worker.SaveSnapshot(name);
        UpdateOverall();
        return snap;
    }

    public void DeleteSnapshot(BackupInfo snapshot)
    {
        _backups.Delete(snapshot);
        _log.Info($"{snapshot.VersionFolder}: deleted the {snapshot.Description.ToLowerInvariant()} ({snapshot.Path}).");
    }

    /// <summary>Every computer that syncs any of the switched-on game versions, this one first.</summary>
    public IReadOnlyList<DeviceInfo> Computers()
    {
        List<VersionSync> workers;
        workers = Volatile.Read(ref _workers).ToList();
        return Devices.Merge(workers.Select(w => (w.Version.Key, (IEnumerable<DeviceInfo>)Devices.Read(_fs, w.Cloud))), _machineName);
    }

    public string MachineName => _machineName;

    // ------------------------------------------------------------------ status and notices

    private void CheckDriveNotice()
    {
        if (Drive is { Found: true })
        {
            _driveMissingSinceUtc = null;
            _driveNoticeSent = false;
            return;
        }
        _driveMissingSinceUtc ??= _clock.UtcNow;
        var since = _driveMissingSinceUtc.Value > _startedUtc ? _driveMissingSinceUtc.Value : _startedUtc;
        if (!_driveNoticeSent && _clock.UtcNow - since >= DriveMissingGrace)
        {
            _driveNoticeSent = true;
            Raise(new Notice(NoticeKind.DriveNotFound, $"{ProviderName} not found",
                $"{ProductInfo.Name} can't find your {ProviderName} folder. Check that the {ProviderName} app is running and signed in."));
        }
    }

    /// <summary>How long the cloud app may be closed before it counts: it restarts to update, and starts slowly at sign-in.</summary>
    public static readonly TimeSpan CloudAppGrace = TimeSpan.FromMinutes(2);

    /// <summary>The cloud app's program, when it is installed but isn't running (at once, without the grace time).</summary>
    public string? ClosedCloudApp { get; private set; }

    private DateTime? _cloudAppClosedSinceUtc;
    private DateTime? _cloudAppNoticeUtc;
    private bool _heldNoticeSent;

    /// <summary>The cloud app has been closed long enough to say so: nothing goes out or comes in.</summary>
    public bool CloudAppClosed => ClosedCloudApp != null && !CloudAppOpening && _cloudAppClosedSinceUtc is { } since && _clock.UtcNow - since >= CloudAppGrace;

    /// <summary>Starts a program (path, options). Set by the app; without it the cloud app is never opened automatically.</summary>
    public Action<string, string>? StartProgram { get; set; }

    /// <summary>How long the cloud app gets to start after it was opened automatically, before the player is told.</summary>
    public static readonly TimeSpan CloudAppStartTime = TimeSpan.FromMinutes(1);

    /// <summary>Closed again this soon after being opened automatically: the player wants it closed, so it's left alone.</summary>
    public static readonly TimeSpan CloudAppLeaveAlone = TimeSpan.FromHours(1);

    private DateTime? _cloudAppOpenedUtc;
    private bool _mayOpenCloudApp;

    private bool CloudAppOpening => _cloudAppOpenedUtc is { } at && _clock.UtcNow - at < CloudAppStartTime
                                    && _cloudAppClosedSinceUtc is { } since && at >= since;

    /// <summary>
    /// Opens the cloud app, once each time it's found closed. Never during a game (it could take the screen), while
    /// syncing is paused, or before setup is done.
    /// </summary>
    private void OpenCloudAppIfClosed()
    {
        if (!CloudAppClosed || !_mayOpenCloudApp || StartProgram == null || ClosedCloudApp is not { } app) return;
        if (!Settings.OpenCloudApp || !Settings.SetupComplete || Settings.Paused || _workers.Count == 0) return;
        if (Watcher.Snapshot().Count > 0) return;
        _mayOpenCloudApp = false;
        try
        {
            StartProgram(app, CloudApp.QuietArguments(_registry, _env, app));
            _cloudAppOpenedUtc = _clock.UtcNow;
            _log.Info($"{ProviderName} wasn't running, so {ProductInfo.Name} opened it.");
        }
        catch (Exception e) { _log.Warn($"Couldn't open {ProviderName}: {e.Message}"); }
    }

    /// <summary>Opens the cloud app because the player asked to. Throws when it can't be started.</summary>
    public void OpenCloudAppNow()
    {
        if (ClosedCloudApp is not { } app || StartProgram == null) return;
        StartProgram(app, CloudApp.QuietArguments(_registry, _env, app));
        _log.Info($"Opened {ProviderName}, as you asked.");
    }

    private void CheckCloudApp()
    {
        ClosedCloudApp = Drive is { Found: true } ? CloudApp.InstalledButClosed(_fs, _processes, _env, EffectiveProvider()) : null;
        foreach (var w in _workers) w.CloudAppClosed = ClosedCloudApp != null;
        if (ClosedCloudApp == null)
        {
            if (_cloudAppNoticeUtc != null || _heldNoticeSent) _log.Info($"{ProviderName} is running again.");
            _cloudAppClosedSinceUtc = _cloudAppNoticeUtc = null;
            _heldNoticeSent = false;
            return;
        }
        if (_cloudAppClosedSinceUtc == null)
        {
            _cloudAppClosedSinceUtc = _clock.UtcNow;
            _mayOpenCloudApp = _cloudAppOpenedUtc is not { } opened || _clock.UtcNow - opened >= CloudAppLeaveAlone;
        }
        OpenCloudAppIfClosed();
        if (_cloudAppNoticeUtc == null) NoticeCloudAppClosed();
    }

    /// <summary>Told once per outage, and again when a game starts later on: playing now would be on older settings.</summary>
    private void NoticeCloudAppClosed()
    {
        if (!CloudAppClosed || Settings.Paused || _workers.Count == 0) return;
        if (_cloudAppNoticeUtc is { } last && _clock.UtcNow - last < TimeSpan.FromMinutes(30)) return;
        _cloudAppNoticeUtc = _clock.UtcNow;
        _log.Warn($"{ProviderName} isn't running, so nothing is uploaded or downloaded until it is.");
        Raise(new Notice(NoticeKind.CloudAppClosed, L.F("{0} isn't running", ProviderName),
            L.F("Your settings can't sync until it is. Open {0} before you play, so you have the latest ones from your other computers.", ProviderName)));
    }

    /// <summary>The game closed and its settings can't go anywhere: said once, however recently the player was told.</summary>
    private void NoticeHeldUploads()
    {
        if (_heldNoticeSent || !CloudAppClosed || Settings.Paused || !_workers.Any(w => w.HeldByCloudApp)) return;
        _heldNoticeSent = true;
        _cloudAppNoticeUtc = _clock.UtcNow;
        Raise(new Notice(NoticeKind.CloudAppClosed, L.T("Your settings aren't uploaded yet"),
            L.F("{0} isn't running. Open it, and your settings upload by themselves a few minutes later.", ProviderName)));
    }

    private void CheckLog()
    {
        if (_log.WriteFailure is { } failure)
        {
            if (!_logNoticeSent) Raise(new Notice(NoticeKind.LogFailed, $"{ProductInfo.Name} can't write its log", failure));
            _logNoticeSent = true;
        }
        else _logNoticeSent = false;
    }

    private void NotifyFor(VersionSync w)
    {
        var key = (w.Version.FolderName, w.Status);
        if (w.Status is SyncStatus.NeedsAttention or SyncStatus.Error)
        {
            if (!_notified.Add(key)) return;
            var kind = w.State.Conflict != null ? NoticeKind.Conflict : NoticeKind.SyncFailed;
            var title = kind == NoticeKind.Conflict ? $"{w.Version.Key}: choose which settings to keep" : $"{w.Version.Key}: sync problem";
            Raise(new Notice(kind, title, w.StatusText));
        }
        else
        {
            _notified.RemoveWhere(n => n.version == w.Version.FolderName);
        }
    }

    private void Raise(Notice notice)
    {
        try { NoticeRaised?.Invoke(notice); }
        catch (Exception e) { _log.Warn($"Could not show a notification: {e.Message}"); }
    }

    private void UpdateOverall()
    {
        List<VersionSync> workers;
        workers = Volatile.Read(ref _workers).ToList();

        (OverallState state, string text) = (OverallState.InSync, "In sync");
        if (Settings.Paused) (state, text) = (OverallState.Paused, Settings.PausedUntilUtc is { } until ? $"Paused until {StatusWords.Until(until, _clock.UtcNow)}" : "Paused");
        else if (workers.Any(w => w.Status == SyncStatus.Syncing)) (state, text) = (OverallState.Syncing, "Syncing");
        else if (workers.Any(w => w.Status is SyncStatus.GameRunning or SyncStatus.WaitingAfterClose or SyncStatus.WaitingForCloud))
            (state, text) = (OverallState.Waiting, workers.Any(w => w.Status == SyncStatus.GameRunning) ? "Waiting: game running" : "Waiting");

        // Attention overrides everything except an explicit pause of normal syncing.
        if (_movedAway != null) (state, text) = (OverallState.NeedsAttention, $"Settings moved to {_movedAway.Provider.DisplayName()}: switch this PC too");
        else if (Wow is { Found: false }) (state, text) = (OverallState.NeedsAttention, "World of Warcraft not found");
        else if (Drive is { Found: false } && _driveMissingSinceUtc is { } since && _clock.UtcNow - since >= DriveMissingGrace)
            (state, text) = (OverallState.NeedsAttention, $"{ProviderName} not found");
        else if (Drive is { Found: false }) (state, text) = (OverallState.Waiting, $"Waiting for {ProviderName}");
        else if (workers.FirstOrDefault(w => w.Status is SyncStatus.NeedsAttention or SyncStatus.Error) is { } bad)
            (state, text) = (OverallState.NeedsAttention, $"{bad.Version.Key}: {bad.StatusText}");
        else if (CloudAppClosed && !Settings.Paused) (state, text) = (OverallState.NeedsAttention, $"{ProviderName} isn't running");
        else if (ClosedCloudApp != null && state == OverallState.InSync) (state, text) = (OverallState.Waiting, "Waiting");
        else if (_log.WriteFailure != null) (state, text) = (OverallState.NeedsAttention, "Log can't be written");
        else if (Wow is { Found: true } && workers.Count == 0 && Drive is { Found: true })
            (state, text) = (OverallState.NeedsAttention, "No game version is switched on");

        State = state;
        StateText = text;
        try { Changed?.Invoke(); } catch (Exception e) { _log.Warn($"Status refresh failed: {e.Message}"); }
    }

    private void TrySaveSettings()
    {
        try { _settingsStore.Save(Settings); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"Could not save settings: {e.Message}");
        }
    }

    // ------------------------------------------------------------------ diagnostics

    public IReadOnlyList<LogLine> RecentLog(int max = 200) => _log.Recent(max);

    /// <summary>The app's log, for the windows' own messages (start at login and the like).</summary>
    public ILog Log => _log;

    /// <summary>
    /// The diagnostics with personal details replaced (home folder, computer and account names, full folder paths),
    /// for "Report a problem": the player still reviews them on GitHub before anything is sent.
    /// </summary>
    public string RedactedDiagnostics()
    {
        var paths = new List<(string, string)>
        {
            (Paths.Data, $"%LOCALAPPDATA%\\{ProductInfo.Id}"),
            (_env.LocalAppData, "%LOCALAPPDATA%"),
            (_env.UserProfile, "~"),
        };
        if (Drive?.MyDrivePath is { } drive) paths.Add((drive, $"<{ProviderName} folder>"));
        foreach (var install in Wow?.Installs ?? []) paths.Add((install.Root, "<World of Warcraft folder>"));
        var names = new List<(string, string)> { (_machineName, "<this computer>"), (_env.UserName, "<user>") };
        return Feedback.Redact(Diagnostics(), paths, names);
    }

    /// <summary>
    /// The release notes to show once after an update ("What's new"), or null. A new install records its version
    /// without showing anything; later versions show their notes the first time they run.
    /// </summary>
    public string? TakeWhatsNew()
    {
        var current = ProductInfo.DisplayVersion;   // each beta has its own notes, so a new beta counts too
        string? seen;
        lock (_gate)
        {
            seen = Settings.LastSeenVersion;
            if (seen == current) return null;
            Settings.LastSeenVersion = current;
            TrySaveSettings();
        }
        return seen == null && !Settings.SetupComplete ? null : ReleaseNotes.Current;
    }

    /// <summary>Paths, versions and the last 200 log lines, for "Copy diagnostics".</summary>
    public string Diagnostics()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"{ProductInfo.Name} {ProductInfo.DisplayVersion} on {_machineName} ({Environment.OSVersion}), user {_env.UserName}, elevated: {_env.IsElevated}");
        sb.AppendLine($"Data folder: {Paths.Data}");
        sb.AppendLine($"State: {State} - {StateText}; paused: {Settings.Paused}");
        sb.AppendLine();
        sb.AppendLine($"World of Warcraft ({Wow?.Source}):");
        foreach (var i in Wow?.Installs ?? []) sb.AppendLine($"  {i.Root} [{string.Join(", ", i.Products.Select(p => $"{p.Uid}:{p.GameFolder}:{p.Version}"))}]");
        foreach (var a in Wow?.Attempts ?? []) sb.AppendLine($"  - {a}");
        sb.AppendLine($"{ProviderName} ({(Drive == null ? "not checked" : DescribeDrive())}): {Drive?.MyDrivePath ?? "not found"}");
        foreach (var a in Drive?.Attempts ?? []) sb.AppendLine($"  - {a}");
        sb.AppendLine();
        sb.AppendLine("Game versions:");
        foreach (var v in Versions)
            sb.AppendLine($"  {v.FolderName}: {(IsEnabled(v) ? "on" : "off")}, launched: {v.CanEnable}, product: {v.ProductUid ?? "-"} {v.ClientVersion}");
        foreach (var w in Workers)
        {
            var s = w.State;
            sb.AppendLine($"  {w.Version.FolderName}: {w.Status} - {w.StatusText}; cloud {w.Cloud.Account}; joined {s.Joined}; pending push {s.PendingPush}; " +
                          $"last push {s.LastPushUtc?.ToLocalTime():g}; last pull {s.LastPullUtc?.ToLocalTime():g}; conflict {(s.Conflict != null ? s.Conflict.Reason : "none")}; last error {s.LastError ?? "none"}");
        }
        sb.AppendLine();
        sb.AppendLine("Last 200 log lines:");
        foreach (var line in _log.Recent(200)) sb.AppendLine(line.ToString());
        return sb.ToString();
    }
}

