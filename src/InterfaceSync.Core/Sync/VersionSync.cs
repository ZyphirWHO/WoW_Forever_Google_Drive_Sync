using System.Security.Cryptography;
using System.Text;
using InterfaceSync.Core.Abstractions;
using InterfaceSync.Core.Backup;
using InterfaceSync.Core.Detection;
using InterfaceSync.Core.Logging;

namespace InterfaceSync.Core.Sync;

public enum SyncStatus
{
    Idle,
    GameRunning,
    WaitingAfterClose,
    Syncing,
    WaitingForCloud,
    NeedsAttention,
    Paused,
    Error,
}

/// <summary>An upload or download in progress: "Uploading" or "Downloading", files done of the total.</summary>
public sealed record SyncProgress(string Action, int Done, int Total)
{
    public const string Uploading = "Uploading", Downloading = "Downloading";
}

public enum SyncOutcome
{
    NothingToDo,
    Pushed,
    Pulled,
    Waiting,
    Conflict,
    Refused,
    Cancelled,
    Failed,
    Busy,
}

/// <summary>Timing rules, kept together so tests can see them.</summary>
public sealed class SyncTiming
{
    /// <summary>
    /// Wait after the game closes before pushing. WoW has written everything by the time its process ends; this is a
    /// short margin, kept small because players often shut the computer down right after quitting.
    /// </summary>
    public TimeSpan WaitAfterClose { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Pull only when the cloud's newest file is at least this much newer than the local newest.</summary>
    public TimeSpan PullMargin { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Opened on older settings and closed within this long: the session is treated as not really played, and the
    /// newer settings are downloaded instead of asking which to keep.
    /// </summary>
    public TimeSpan QuickQuit { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Settings changed in two places count as one session after the other (and the later one is kept without asking)
    /// only when the earlier one ended at least this long before the later one began: room for clocks that differ.
    /// </summary>
    public TimeSpan SessionGap { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// After the computer wakes or the app starts, an upload waits this long, so the cloud app can first bring in what
    /// other computers uploaded meanwhile. Not when shutting down, and not for "Sync now".
    /// </summary>
    public TimeSpan SettleAfterAway { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>No poll for this long means the computer was asleep.</summary>
    public TimeSpan AwayGap { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// When another computer uploaded without this one's settings and none of the awaited files changed for this long,
    /// they aren't coming: the player is asked instead of waiting on.
    /// </summary>
    public TimeSpan StuckAfter { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>Settings changed in two places, one session after the other: which one was kept without asking.</summary>
public sealed record KeptLatest(bool KeptThisComputer, string ThisComputer, string OtherComputer);

/// <summary>
/// Keeps one game version's WTF\Account in step with its cloud copy. One instance per enabled
/// version; never runs two operations on the same version at once. Call <see cref="Tick"/> on every poll.
/// </summary>
public sealed class VersionSync
{
    private static readonly string StagingSuffix = "." + ProductInfo.Id.ToLowerInvariant() + "-staging";
    private static readonly string OldSuffix = "." + ProductInfo.Id.ToLowerInvariant() + "-old";

    private readonly IFileSystem _fs;
    private readonly IClock _clock;
    private readonly BackupStore _backups;
    private readonly StateStore _states;
    private readonly ILog _log;
    private readonly string _machineName;
    private readonly Func<bool> _isGameRunning;
    private readonly SyncTiming _timing;
    private readonly object _gate = new();

    private bool _wasRunning;
    private DateTime? _closedAtUtc;
    private string? _lastLoggedProblem;
    private DateTime? _lastTickUtc;
    private bool _cloudAppClosed;
    private DateTime? _settleUntilUtc;
    private string? _awaitedKey;
    private DateTime _awaitedSinceUtc;

    public VersionSync(
        GameVersion version,
        CloudLayout cloud,
        IFileSystem fs,
        IClock clock,
        BackupStore backups,
        StateStore states,
        ILog log,
        string machineName,
        Func<bool> isGameRunning,
        SyncTiming? timing = null)
    {
        Version = version;
        Cloud = cloud;
        _fs = fs;
        _clock = clock;
        _backups = backups;
        _states = states;
        _log = log;
        _machineName = machineName;
        _isGameRunning = isGameRunning;
        _timing = timing ?? new SyncTiming();
        State = _states.Load(version.FolderName);
        State.LocalManifest = State.LocalManifest?.WithoutConflictCopies();
        Status = State.Conflict != null ? SyncStatus.NeedsAttention : SyncStatus.Idle;
    }

    public GameVersion Version { get; }
    public CloudLayout Cloud { get; }
    public VersionState State { get; private set; }
    public SyncStatus Status { get; private set; }
    public string StatusText { get; private set; } = "";
    public bool Paused { get; set; }

    /// <summary>"Choose what syncs": what this computer leaves out (set by the service from the settings).</summary>
    public SyncRules Rules { get; set; } = SyncRules.None;

    /// <summary>The rules this sync runs with (see <see cref="ChooseRules"/>).</summary>
    private SyncRules _active = SyncRules.None;

    /// <summary>This computer's settings, without what it leaves out.</summary>
    private FolderScan ScanLocal() => _active.Keep(FolderScanner.Scan(_fs, LocalAccount));

    /// <summary>What an upload or download in progress has done so far ("Uploading", 12 of 40 files), or null.</summary>
    public SyncProgress? Progress { get; private set; }

    /// <summary>Raised as files are copied (at most a few times a second) and when the copying ends.</summary>
    public event Action<VersionSync>? ProgressChanged;

    private DateTime _progressReportedUtc;

    private void ReportProgress(string action, int done, int total, bool force = false)
    {
        Progress = total > 0 ? new SyncProgress(action, done, total) : null;
        var now = DateTime.UtcNow;
        if (!force && now - _progressReportedUtc < TimeSpan.FromMilliseconds(250)) return;
        _progressReportedUtc = now;
        try { ProgressChanged?.Invoke(this); } catch (Exception) { }
    }

    private void EndProgress()
    {
        if (Progress == null) return;
        Progress = null;
        try { ProgressChanged?.Invoke(this); } catch (Exception) { }
    }

    /// <summary>Raised after each upload, download, restore or conflict, for the activity timeline.</summary>
    public event Action<ActivityEntry>? Activity;

    /// <summary>Raised when the game is seen starting (to check whether it was just updated).</summary>
    public event Action<VersionSync>? GameStarted;

    /// <summary>Raised when the settings the game wrote as it closed have been uploaded.</summary>
    public event Action<VersionSync>? UploadedAfterGame;

    /// <summary>
    /// Raised when the game starts while newer settings from another computer (named) haven't been copied in: quitting
    /// within a few minutes downloads them instead.
    /// </summary>
    public event Action<VersionSync, string>? StartedOnOlderSettings;

    /// <summary>Raised when settings changed in two places one after the other and the latest session was kept without asking.</summary>
    public event Action<VersionSync, KeptLatest>? KeptLatestSession;

    private DateTime? _runningSinceUtc;   // when this run of the game was first seen
    private string? _olderThan;           // the computer whose newer settings were waiting when the game started

    private bool _afterGame;   // the game closed and its settings haven't been uploaded yet

    /// <summary>
    /// The game closed and its settings still have to be uploaded (not while paused or waiting for the player to
    /// choose which settings to keep): shutting the computer down now would leave them behind.
    /// </summary>
    public bool UploadDue =>
        !Paused && State.Conflict == null && (State.PendingPush || Status is SyncStatus.WaitingAfterClose or SyncStatus.Syncing);

    /// <summary>The game was just played here and what it saved still has to be uploaded (not an upload left from before a restart).</summary>
    public bool AfterGameUploadDue => _afterGame && UploadDue && Status != SyncStatus.GameRunning;

    /// <summary>When the settings from the game just played were copied to the cloud folder; null once a game runs again.</summary>
    public DateTime? UploadedAfterGameUtc { get; private set; }

    /// <summary>
    /// The cloud app isn't running (set by the service before each look). Its folder may be out of date and nothing copied
    /// there would be uploaded, so uploads wait. Once it runs again it first gets time to bring in newer settings.
    /// </summary>
    public bool CloudAppClosed
    {
        get => _cloudAppClosed;
        set
        {
            if (_cloudAppClosed && !value) _settleUntilUtc = _clock.UtcNow + _timing.SettleAfterAway;
            _cloudAppClosed = value;
        }
    }

    /// <summary>An upload is being held back because the cloud app isn't running.</summary>
    public bool HeldByCloudApp => CloudAppClosed && UploadDue && Status == SyncStatus.WaitingForCloud;

    /// <summary>The game is running or just closed: worth checking every couple of seconds rather than every 15.</summary>
    public bool WatchClosely => (UploadDue && !CloudAppClosed) || Status is SyncStatus.GameRunning;

    /// <summary>
    /// Uploads what the game left behind right away, without the after-close wait (the computer is shutting down).
    /// Does nothing while the game still runs. True when nothing is left to upload.
    /// </summary>
    public bool FinishUpload(TimeSpan wait)
    {
        if (!Monitor.TryEnter(_gate, wait)) return !UploadDue;
        try
        {
            if (!UploadDue && !_wasRunning) return true;
            if (_isGameRunning()) return false;     // still open: whatever it writes is uploaded when it next starts
            if (_wasRunning)
            {
                // closed since the last look (the player quit and shut down at once)
                NoteGameClosed(_clock.UtcNow);
                _wasRunning = false;
                _afterGame = true;
                State.PendingPush = true;
                Save();
            }
            if (Paused || State.Conflict != null) return true;
            _closedAtUtc = null;
            _settleUntilUtc = null;
            _log.Info($"{Name}: the computer is shutting down or {ProductInfo.Name} is closing: uploading now.");
            AfterGame(Guard(() => Evaluate(manual: false)));
            return !UploadDue;
        }
        finally { Monitor.Exit(_gate); }
    }

    private SyncOutcome AfterGame(SyncOutcome outcome)
    {
        if (outcome is SyncOutcome.Waiting or SyncOutcome.Busy) return outcome;
        if (_afterGame && outcome == SyncOutcome.Pushed)
        {
            UploadedAfterGameUtc = _clock.UtcNow;
            try { UploadedAfterGame?.Invoke(this); }
            catch (Exception e) { _log.Warn($"{Name}: {e.Message}"); }
        }
        _afterGame = false;
        return outcome;
    }

    private void Record(ActivityEntry entry)
    {
        try { Activity?.Invoke(entry); }
        catch (Exception e) { _log.Warn($"{Name}: couldn't record activity ({e.Message})."); }
    }

    /// <summary>The player's setup choice for this version's first sync (only used while not yet joined).</summary>
    public Settings.FirstSyncChoice FirstSyncChoice { get; set; }

    /// <summary>What the first sync would find, for the setup window. Reads only; never writes anything.</summary>
    public FirstSyncPreview Preview()
    {
        lock (_gate)
        {
            var cloud = ReadCloud();
            _active = Rules;
            var local = ScanLocal().Manifest;
            bool cloudHasData = cloud.Readiness is CloudReadiness.Ready or CloudReadiness.Incomplete or CloudReadiness.OnlineOnly or CloudReadiness.Writing;
            return new FirstSyncPreview(
                Version.FolderName, Cloud.ProviderName, State.Joined, cloudHasData,
                cloud.Commit?.PushedBy is { Length: > 0 } by ? by : null,
                cloud.Files?.NewestUtc, local.IsEmpty ? null : local.NewestUtc,
                cloud.Readiness == CloudReadiness.Stale ? cloud.Problem : null);
        }
    }

    private string Name => Version.FolderName;
    private string LocalAccount => Version.AccountPath;

    // ------------------------------------------------------------------ polling

    /// <summary>Called on every poll (15 s in the app). Detects game start/exit and runs the sync rules.</summary>
    public SyncOutcome Tick()
    {
        if (!Monitor.TryEnter(_gate)) return SyncOutcome.Busy;
        try
        {
            bool running = _isGameRunning();
            var now = _clock.UtcNow;
            NoteAway(now);

            if (running)
            {
                if (!_wasRunning)
                {
                    _log.Info($"{Name}: game started. Syncing waits until it closes.");
                    _runningSinceUtc = now;
                    _olderThan = NewerSettingsWaiting();
                    try { GameStarted?.Invoke(this); }
                    catch (Exception e) { _log.Warn($"{Name}: {e.Message}"); }
                    if (_olderThan is { } other)
                    {
                        _log.Warn($"{Name}: the game started before the newer settings from {other} were copied in. " +
                                  $"Quitting within {_timing.QuickQuit.TotalMinutes:0} minutes downloads them instead.");
                        try { StartedOnOlderSettings?.Invoke(this, other); }
                        catch (Exception e) { _log.Warn($"{Name}: {e.Message}"); }
                    }
                }
                _wasRunning = true;
                _closedAtUtc = null;
                UploadedAfterGameUtc = null;
                SetStatus(SyncStatus.GameRunning, _olderThan != null ? "Game running on older settings: quit it to get the newer ones" : "Game running");
                return SyncOutcome.Waiting;
            }

            if (_wasRunning)
            {
                NoteGameClosed(now);
                _wasRunning = false;
                _closedAtUtc = now;
                _afterGame = true;
                State.PendingPush = true; // survives a reboot during the wait
                Save();
                if (Paused)
                {
                    _log.Info($"{Name}: game closed. Syncing is paused, so nothing is uploaded until you resume.");
                    SetStatus(SyncStatus.Paused, "Paused (upload waiting)");
                    return SyncOutcome.NothingToDo;
                }
                _log.Info($"{Name}: game closed. Pushing in {_timing.WaitAfterClose.TotalSeconds:0} seconds.");
                SetStatus(SyncStatus.WaitingAfterClose, "Game closed, waiting for it to finish writing");
                return SyncOutcome.Waiting;
            }

            if (_closedAtUtc is { } closed && now - closed < _timing.WaitAfterClose)
                return SyncOutcome.Waiting;
            _closedAtUtc = null;

            if (State.Conflict != null)
            {
                SetStatus(SyncStatus.NeedsAttention, "Settings changed on this PC and in the cloud: choose which to keep");
                return SyncOutcome.Conflict;
            }

            if (Paused)
            {
                SetStatus(SyncStatus.Paused, State.PendingPush ? "Paused (push waiting)" : "Paused");
                return SyncOutcome.NothingToDo;
            }

            return AfterGame(Guard(() => Evaluate(manual: false)));
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    /// <summary>
    /// Whether another computer uploaded settings this one hasn't copied in yet (also while its files are still
    /// arriving): that computer's name, or null.
    /// </summary>
    private string? NewerSettingsWaiting()
    {
        try
        {
            if (!State.Joined || State.Conflict != null || Paused) return null;
            var cloud = ReadCloud();
            if (cloud.CommitId == null || cloud.CommitId == State.LastCommitId) return null;
            if (cloud.Readiness is not (CloudReadiness.Ready or CloudReadiness.Writing or CloudReadiness.Incomplete or CloudReadiness.OnlineOnly)) return null;
            var by = cloud.Commit?.PushedBy;
            if (string.Equals(by, _machineName, StringComparison.OrdinalIgnoreCase)) return null;
            // Moved on only in what this computer leaves out, or to the same settings: nothing to copy in.
            if (cloud.Files != null && State.LocalManifest != null && _active.Keep(cloud.Files).IsEquivalentTo(_active.Keep(State.LocalManifest))) return null;
            return by is { Length: > 0 } ? by : "another computer";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Notices that the app just started after a while, or that the computer slept (no polls for minutes).</summary>
    private void NoteAway(DateTime now)
    {
        var lastSync = State.LastPushUtc > State.LastPullUtc || State.LastPullUtc == null ? State.LastPushUtc : State.LastPullUtc;
        if ((_lastTickUtc ?? lastSync) is { } last && now - last > _timing.AwayGap)
            _settleUntilUtc = now + _timing.SettleAfterAway;
        _lastTickUtc = now;
    }

    /// <summary>
    /// The cloud's current upload was made by a computer that didn't have the settings this one last synced (its cloud
    /// app hadn't downloaded them yet), so it isn't simply "newer": taking it would drop this computer's changes, and
    /// files this computer uploaded in between can sit in the cloud where the other's list expects its own older ones.
    /// </summary>
    private bool MissedOurSettings(FolderScan local, CloudSnapshot cloud)
    {
        if (cloud.Commit is not { } commit || cloud.Files is not { } files) return false;
        if (State.LastCommitId is not { } last || commit.CommitId == last) return false;
        if (cloud.Readiness is not (CloudReadiness.Ready or CloudReadiness.Incomplete)) return false;
        if (string.Equals(commit.PushedBy, _machineName, StringComparison.OrdinalIgnoreCase)) return false;
        var theirs = _active.Keep(files);
        if (theirs.IsEquivalentTo(local.Manifest)) return false;

        if (commit.Ancestors is { } history)
        {
            // Only certain when the recorded history reaches back past our upload.
            var ourTime = State.LastCommitAtUtc ?? (State.LastPushUtc > (State.LastPullUtc ?? DateTime.MinValue) ? State.LastPushUtc : null);
            return ourTime is { } at && history.Count > 0 && history.All(h => h.Id != last) && history.Min(h => h.PushedAtUtc) < at;
        }

        // Uploaded by a version that recorded no history: it lists older versions of files than the ones last synced
        // here. While files are missing, that counts only for a file the cloud still holds as this computer had it.
        if (State.LocalManifest is not { } synced) return false;
        var ours = _active.Keep(synced).ToLookup();
        return theirs.Entries.Any(e => ours.TryGetValue(e.RelativePath, out var o) && o.LastWriteUtc > e.LastWriteUtc + Manifest.TimeTolerance
            && (cloud.Readiness == CloudReadiness.Ready
                || cloud.Awaited.TryGetValue(e.RelativePath, out var inCloud) && inCloud != null && Manifest.SameFile(inCloud, o)));
    }

    /// <summary>Whether the awaited files have stopped arriving (or none are awaited).</summary>
    private bool StoppedArriving(CloudSnapshot cloud)
    {
        if (cloud.Readiness == CloudReadiness.Ready) return true;
        var key = cloud.CommitId + "|" + string.Join("|", cloud.Awaited.Select(a => $"{a.Key}:{a.Value?.Size}"));
        if (key != _awaitedKey)
        {
            _awaitedKey = key;
            _awaitedSinceUtc = _clock.UtcNow;
        }
        return _clock.UtcNow - _awaitedSinceUtc >= _timing.StuckAfter;
    }

    /// <summary>The game closed: a quick quit after starting on older settings means "download the newer ones".</summary>
    private void NoteGameClosed(DateTime now)
    {
        if (_olderThan is { } other && _runningSinceUtc is { } since && now - since <= _timing.QuickQuit)
        {
            State.PullAfterQuickQuit = true;
            _log.Info($"{Name}: the game was closed {(now - since).TotalMinutes:0.#} minute(s) after starting on older settings, " +
                      $"so the newer settings from {other} are downloaded instead (this PC's are backed up first).");
        }
        _olderThan = null;
        _runningSinceUtc = null;
    }

    /// <summary>
    /// Settings changed here and on another computer since the last sync. When one computer's changes all came after
    /// the other's (the player quit on one, then played on the other), that later session is the one to keep: Local or
    /// Cloud. Null when they overlap in time or it can't be told; then the player chooses.
    /// </summary>
    private KeepChoice? LaterSession(FolderScan local, CloudSnapshot cloud)
    {
        if (State.LocalManifest is not { } last || cloud.Files is not { } cloudFiles) return null;
        var before = _active.Keep(last).ToLookup();
        // WoW saves by renaming the previous file to .bak or .old, which keeps that file's time: from the session before,
        // possibly the other computer's. It says nothing about when this session was, and would make them look overlapped.
        static bool Differs(ManifestEntry e, Dictionary<string, ManifestEntry> before) =>
            !e.RelativePath.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) && !e.RelativePath.EndsWith(".old", StringComparison.OrdinalIgnoreCase)
            && !(before.TryGetValue(e.RelativePath, out var b) && Manifest.SameFile(e, b));
        var mine = local.Manifest.Entries.Where(e => Differs(e, before)).ToList();
        var theirs = _active.Keep(cloudFiles).Entries.Where(e => Differs(e, before)).ToList();
        if (mine.Count == 0) return theirs.Count == 0 ? null : KeepChoice.Cloud;
        if (theirs.Count == 0) return KeepChoice.Local;
        var gap = _timing.SessionGap;
        if (mine.Min(e => e.LastWriteUtc) > theirs.Max(e => e.LastWriteUtc) + gap) return KeepChoice.Local;
        // A file from before the last sync isn't a change made since: cloud apps don't always pass on a new date for an
        // unchanged file, so each computer can list its own. Only what the other computer wrote since then is its session.
        var since = theirs.Where(e => !(e.LastWriteUtc <= State.LastCommitAtUtc)).ToList();
        if (since.Count > 0 && since.Min(e => e.LastWriteUtc) > mine.Max(e => e.LastWriteUtc) + gap) return KeepChoice.Cloud;
        return null;
    }

    /// <summary>Keeps the later session's settings without asking; the other copy is backed up (by the upload or download).</summary>
    private SyncOutcome KeepLatest(KeepChoice keep, FolderScan local, CloudSnapshot cloud)
    {
        var other = cloud.Commit?.PushedBy is { Length: > 0 } by ? by : "another computer";
        if (cloud.Readiness != CloudReadiness.Ready)
        {
            // Not over a copy still arriving: its backup would be incomplete. Decided again once it has all arrived.
            SetStatus(SyncStatus.WaitingForCloud, cloud.Problem ?? $"Waiting for {Cloud.ProviderName}");
            return SyncOutcome.Waiting;
        }
        _log.Info(keep == KeepChoice.Local
            ? $"{Name}: settings changed here and on {other}, but every change here came after {other}'s, so this PC's settings from the latest session are kept and uploaded (the cloud copy is backed up first)."
            : $"{Name}: settings changed here and on {other}, but every change on {other} came after this PC's, so {other}'s settings from the latest session are kept and downloaded (this PC's are backed up first).");
        var outcome = keep == KeepChoice.Local ? Push(local, cloud, force: true) : Pull(cloud, force: true, reason: "before-keep-cloud");
        if (outcome is SyncOutcome.Pushed or SyncOutcome.Pulled)
        {
            var info = new KeptLatest(keep == KeepChoice.Local, _machineName, other);
            Record(new ActivityEntry
            {
                Utc = _clock.UtcNow, Version = Name, Kind = ActivityKind.Resolved, Computer = keep == KeepChoice.Local ? _machineName : other,
                Summary = $"Kept the settings from the latest session ({(keep == KeepChoice.Local ? _machineName : other)})",
            });
            try { KeptLatestSession?.Invoke(this, info); }
            catch (Exception e) { _log.Warn($"{Name}: {e.Message}"); }
        }
        return outcome;
    }

    /// <summary>Manual "Sync now": same rules, without the after-close wait.</summary>
    public SyncOutcome SyncNow()
    {
        lock (_gate)
        {
            if (_isGameRunning())
            {
                SetStatus(SyncStatus.GameRunning, "Game running");
                return SyncOutcome.Waiting;
            }
            if (State.Conflict != null) return SyncOutcome.Conflict;
            _closedAtUtc = null;
            return AfterGame(Guard(() => Evaluate(manual: true)));
        }
    }

    private SyncOutcome Evaluate(bool manual)
    {
        CheckCloudFolderChange();
        if (!State.Joined) return FirstJoin();

        var cloud = ReadCloud();
        if (ChooseRules(cloud) is { } included) return included;
        var local = ScanLocal();
        bool localChanged = !local.Manifest.IsEquivalentTo(_active.Keep(State.LocalManifest));

        if (MissedOurSettings(local, cloud))
        {
            if (!StoppedArriving(cloud))
            {
                SetStatus(SyncStatus.WaitingForCloud, cloud.Problem ?? $"Waiting for {Cloud.ProviderName}");
                return SyncOutcome.Waiting;
            }
            return RaiseConflict(local, cloud,
                $"{cloud.Commit!.PushedBy} uploaded its settings without having this PC's latest ones" +
                (cloud.Readiness == CloudReadiness.Ready ? "." : $", so the cloud copy holds a mix of both ({cloud.Awaited.Count} file(s) it lists were never uploaded)."),
                missedOurs: true);
        }

        if (State.PullAfterQuickQuit)
        {
            // Opened on older settings and closed again at once: the newer settings are what's wanted.
            if (cloud.CommitId == null || cloud.CommitId == State.LastCommitId)
            {
                State.PullAfterQuickQuit = false;   // nothing newer after all: carry on as usual
                Save();
            }
            else if (cloud.Readiness == CloudReadiness.Ready)
                return Pull(cloud, force: true, reason: "before-pull");
            else
            {
                SetStatus(SyncStatus.WaitingForCloud, cloud.Problem ?? $"Waiting for {Cloud.ProviderName}");
                return SyncOutcome.Waiting;
            }
        }

        if (State.PendingPush || localChanged)
        {
            if (!localChanged)
            {
                State.PendingPush = false;
                Save();
                _log.Info($"{Name}: nothing changed locally, no push needed.");
            }
            else if (CloudAppClosed)
            {
                if (!State.PendingPush) { State.PendingPush = true; Save(); }
                LogOnce($"{Name}: {Cloud.ProviderName} isn't running, so the upload waits until it is.");
                SetStatus(SyncStatus.WaitingForCloud, "Not uploaded yet: your cloud app isn't running");
                return SyncOutcome.Waiting;
            }
            else if (!manual && _settleUntilUtc is { } until && _clock.UtcNow < until && cloud.CommitId == State.LastCommitId)
            {
                LogOnce($"{Name}: this computer was just started or woken, so the upload waits until {until.ToLocalTime():t} for {Cloud.ProviderName} to bring in newer settings first.");
                SetStatus(SyncStatus.WaitingForCloud, "Checking for newer settings before uploading");
                return SyncOutcome.Waiting;
            }
            else
            {
                return Push(local, cloud, force: false);
            }
        }

        if (cloud.Readiness == CloudReadiness.Stale) return Refuse(cloud.Problem!);

        if (cloud.Readiness == CloudReadiness.Ready && cloud.CommitId != State.LastCommitId)
        {
            // The cloud moved on only in what this computer leaves out (or to the same settings): nothing to download.
            if (_active.Keep(cloud.Files).IsEquivalentTo(local.Manifest))
            {
                State.LastCommitId = cloud.CommitId;
                State.LastCommitAtUtc = cloud.Commit?.PushedAtUtc;
                Save();
                SetIdle();
                return SyncOutcome.NothingToDo;
            }
            var cloudNewest = _active.Keep(cloud.Files).NewestUtc;
            var localNewest = local.Manifest.NewestUtc;
            if (localNewest == null || (cloudNewest != null && cloudNewest.Value >= localNewest.Value + _timing.PullMargin))
                return Pull(cloud, force: false, reason: "before-pull");

            if (LaterSession(local, cloud) == KeepChoice.Cloud) return Pull(cloud, force: false, reason: "before-pull");
            return RaiseConflict(local, cloud,
                "The cloud copy changed, but it isn't clearly newer than this PC's settings.");
        }

        if (cloud.Readiness is CloudReadiness.Writing or CloudReadiness.Incomplete or CloudReadiness.OnlineOnly
            && cloud.CommitId != State.LastCommitId)
        {
            SetStatus(SyncStatus.WaitingForCloud, cloud.Problem ?? $"Waiting for {Cloud.ProviderName}");
            return SyncOutcome.Waiting;
        }

        SetIdle();
        if (manual) _log.Info($"{Name}: already in sync.");
        return SyncOutcome.NothingToDo;
    }

    /// <summary>
    /// Picks the "choose what syncs" rules for this sync. Leaving more out applies at once (those files are simply
    /// ignored). Switching something back on waits until this computer is in step with the cloud, then downloads the
    /// cloud's copy of just those files (this computer's are backed up first), so an old local copy is never uploaded
    /// over the one the other computers share. Returns the outcome when it did that download, else null.
    /// </summary>
    private SyncOutcome? ChooseRules(CloudSnapshot cloud)
    {
        var applied = State.AppliedRules ?? SyncRules.None;
        if (applied.SameAs(Rules) || !applied.IncludesLessThan(Rules) || !State.Joined
            || cloud.Readiness is CloudReadiness.Missing or CloudReadiness.Empty)
        {
            _active = Rules;
            if (!applied.SameAs(Rules))
            {
                State.AppliedRules = Rules.IsEmpty ? null : Rules.Copy();
                Save();
            }
            return null;
        }

        if (cloud.Readiness == CloudReadiness.Ready && cloud.CommitId == State.LastCommitId)
        {
            _active = Rules;
            // Switched back on by the player: the cloud's copy (the one the other computers share) comes down.
            // An addon installed again: the newer copy wins, so an addon manager briefly removing an addon folder
            // while updating it never costs this computer's latest settings (they're uploaded instead).
            var local = FolderScanner.Scan(_fs, LocalAccount).Manifest.ToLookup();
            var inCloud = cloud.Files!.ToLookup();
            bool LocalIsNewer(string p) => local.TryGetValue(p, out var l) && inCloud.TryGetValue(p, out var c) && l.LastWriteUtc > c.LastWriteUtc + Manifest.TimeTolerance;
            var outcome = Pull(cloud, force: true, reason: "before-sync-again",
                only: p => applied.Excludes(p) && !Rules.Excludes(p) && !(applied.ExcludesOnlyAsNotInstalled(p) && LocalIsNewer(p)));
            if (outcome == SyncOutcome.Pulled)
            {
                State.AppliedRules = Rules.IsEmpty ? null : Rules.Copy();
                Save();
            }
            return outcome;
        }

        // Not in step yet: sync as before (leaving out both old and new choices) and switch back on next time.
        _active = applied.Union(Rules);
        return null;
    }

    /// <summary>
    /// The player switched cloud app or folder. If the new folder holds the same commit (the folder simply
    /// moved), carry on. Otherwise treat it as this PC's first sync there, so the safe first-sync rule applies
    /// instead of assuming the new folder is in step.
    /// </summary>
    private void CheckCloudFolderChange()
    {
        if (!State.Joined) return;
        if (State.CloudFolder == null)
        {
            State.CloudFolder = Cloud.VersionRoot; // state from before this was tracked
            Save();
            return;
        }
        if (PathUtil.SamePath(State.CloudFolder, Cloud.VersionRoot)) return;

        var cloud = ReadCloud();
        if (cloud.CommitId != null && cloud.CommitId == State.LastCommitId)
        {
            _log.Info($"{Name}: the cloud folder moved from {State.CloudFolder} to {Cloud.VersionRoot}; it holds the same settings, so syncing carries on.");
        }
        else
        {
            _log.Info($"{Name}: now using {Cloud.VersionRoot} ({Cloud.ProviderName}) instead of {State.CloudFolder}. Treating this as this PC's first sync there.");
            State.Joined = false;
            State.PendingPush = false;
            State.LastCommitId = null;
        }
        State.CloudFolder = Cloud.VersionRoot;
        Save();
    }

    /// <summary>First sync on this PC: if the cloud already has data, the cloud wins and local is backed up.</summary>
    private SyncOutcome FirstJoin()
    {
        var cloud = ReadCloud();
        _active = Rules;
        State.AppliedRules = Rules.IsEmpty ? null : Rules.Copy();
        switch (cloud.Readiness)
        {
            case CloudReadiness.Ready when FirstSyncChoice == Settings.FirstSyncChoice.UseCloud:
                LogOnce($"{Name}: first sync on this computer. As chosen in setup, the settings already in {Cloud.ProviderName} replace this computer's (backed up first).");
                return Pull(cloud, force: true, reason: "first-join");

            case CloudReadiness.Ready when FirstSyncChoice == Settings.FirstSyncChoice.UseThisComputer:
            {
                LogOnce($"{Name}: first sync on this computer. As chosen in setup, this computer's settings replace the ones in {Cloud.ProviderName} (backed up first).");
                return Push(ScanLocal(), cloud, force: true);
            }

            case CloudReadiness.Ready:
            {
                // A copy with newer settings than the cloud's may mean this PC's cloud folder is out of date, or that
                // this PC was played last: never decide silently. Ask, with both dates and PC names.
                var mine = ScanLocal();
                var localNewest = mine.Manifest.NewestUtc;
                var cloudNewest = _active.Keep(cloud.Files).NewestUtc;
                if (localNewest != null && (cloudNewest == null || localNewest.Value > cloudNewest.Value + Manifest.TimeTolerance))
                {
                    var from = cloud.Commit?.PushedBy is { Length: > 0 } by ? by : "an older version (no PC recorded)";
                    return RaiseConflict(mine, cloud,
                        $"First sync on this PC: its settings (last changed {localNewest.Value.ToLocalTime():g}) are newer than the cloud's " +
                        $"(from {from}, last changed {cloudNewest?.ToLocalTime().ToString("g") ?? "never"}). If {Cloud.ProviderName} on this PC " +
                        "isn't fully synced, the cloud copy shown here may be out of date.");
                }
                LogOnce($"{Name}: first sync on this PC. The cloud already has settings, so they replace this PC's (backed up first).");
                return Pull(cloud, force: true, reason: "first-join");
            }

            case CloudReadiness.Stale:
                return Refuse(cloud.Problem!);

            case CloudReadiness.Writing:
            case CloudReadiness.Incomplete:
            case CloudReadiness.OnlineOnly:
                SetStatus(SyncStatus.WaitingForCloud, cloud.Problem ?? $"Waiting for {Cloud.ProviderName}");
                return SyncOutcome.Waiting;

            default: // Missing or Empty
                var local = ScanLocal();
                if (local.Manifest.IsEmpty)
                {
                    SetStatus(SyncStatus.Idle, "Nothing to sync yet: launch this game version once");
                    return SyncOutcome.NothingToDo;
                }
                var why = cloud.Readiness == CloudReadiness.Missing
                    ? $"the folder {Cloud.Account} does not exist"
                    : $"the folder {Cloud.Account} has no files";
                LogOnce($"{Name}: first sync on this PC. {Cloud.ProviderName} has no settings for this version yet ({why}), so this PC's settings are uploaded.{OtherCloudFolders()}");
                return Push(local, cloud, force: true);
        }
    }

    /// <summary>Names other folders in My Drive\InterfaceSync, so a folder-name mismatch with v1.1 shows in the log.</summary>
    private string OtherCloudFolders()
    {
        var appFolder = PathUtil.Parent(Cloud.VersionRoot);
        if (appFolder == null || !_fs.DirectoryExists(appFolder)) return "";
        var others = _fs.EnumerateDirectories(appFolder).Select(PathUtil.Name)
            .Where(n => !n.Equals(PathUtil.Name(Cloud.VersionRoot), StringComparison.OrdinalIgnoreCase)).ToList();
        return others.Count == 0 ? "" : $" Other folders in {appFolder}: {string.Join(", ", others)}.";
    }

    // ------------------------------------------------------------------ push

    private SyncOutcome Push(FolderScan local, CloudSnapshot cloud, bool force)
    {
        try { return PushFiles(local, cloud, force); }
        finally { EndProgress(); }
    }

    private SyncOutcome PushFiles(FolderScan local, CloudSnapshot cloud, bool force)
    {
        if (!local.Exists || local.Manifest.IsEmpty)
        {
            State.PendingPush = false;
            return Refuse("This PC's settings folder is empty, so it was not uploaded over the cloud copy.");
        }

        if (!force && cloud.Readiness == CloudReadiness.Writing && cloud.Commit?.PushedBy != _machineName)
        {
            SetStatus(SyncStatus.WaitingForCloud, $"{cloud.Commit?.PushedBy} is uploading right now");
            return SyncOutcome.Waiting;
        }

        bool cloudMovedOn = cloud.CommitId != null && cloud.CommitId != State.LastCommitId
                            && cloud.Readiness != CloudReadiness.Writing;
        if (!force && cloudMovedOn)
        {
            if (LaterSession(local, cloud) is { } later) return KeepLatest(later, local, cloud);
            return RaiseConflict(local, cloud, "Settings changed on this PC and on another PC since the last sync.");
        }

        if (cloud.Readiness == CloudReadiness.Stale) return Refuse(cloud.Problem!);
        if (!Cloud.IsSafeWriteTarget(out var unsafeReason))
            return Refuse($"Refused to upload to {Cloud.Account}: {unsafeReason}. Nothing was written.");

        SetStatus(SyncStatus.Syncing, "Uploading settings");
        foreach (var link in local.Links) _log.Warn($"{Name}: skipped folder link '{link}' (links are never synced).");
        ReportConflictCopies(local, "this PC");

        _fs.CreateDirectory(Cloud.Account);
        var cloudScan = FolderScanner.Scan(_fs, Cloud.Account);
        ReportConflictCopies(cloudScan, "the cloud copy");
        var cloudFiles = cloudScan.Manifest.ToLookup();
        var commitId = NewCommitId();
        var history = CommitFile.HistoryAfter(cloud.Commit, State is { LastCommitId: { } last, LastCommitAtUtc: { } lastAt } ? new CommitRef(last, lastAt) : null);

        new CommitFile
        {
            State = CommitState.Writing,
            CommitId = commitId,
            PushedBy = _machineName,
            PushedAtUtc = _clock.UtcNow,
            Files = cloud.Commit?.Files ?? [],
            Ancestors = history,
        }.Write(_fs, Cloud.CommitFile);

        // Never overwrite or delete a cloud file without a backup. With no commit file the cloud copy
        // wasn't written by 2.0 (e.g. v1.1 data), so back up all of it; otherwise just what changes.
        var localLookup = local.Manifest.ToLookup();
        var replaced = local.Manifest.Entries
            .Where(e => cloudFiles.TryGetValue(e.RelativePath, out var c) && !Manifest.SameFile(e, c))
            .Select(e => cloudFiles[e.RelativePath]);
        var removed = cloudScan.Manifest.Entries.Where(e => !localLookup.ContainsKey(e.RelativePath) && !_active.Excludes(e.RelativePath));
        var atRisk = replaced.Concat(removed).ToList();
        if (cloud.Commit == null && FolderScanner.AllFiles(_fs, Cloud.Account).Count > 0)
        {
            var whole = _backups.Create(Name, Cloud.Account, "cloud-before-push-all");
            _log.Info($"{Name}: the cloud copy had no {ProductInfo.Name} commit file, so all of it was backed up first ({whole?.FileCount} files, {whole?.Path}).");
        }
        else if (atRisk.Count > 0)
        {
            var partial = _backups.CreateFromFiles(Name, Cloud.Account, atRisk, "cloud-before-push" + BackupStore.ChangesSuffix);
            _log.Info($"{Name}: backed up {atRisk.Count} cloud file(s) about to be replaced or removed ({partial.Path}).");
        }

        int copied = 0;
        var changedPaths = new List<string>();
        int toCopy = local.Manifest.Entries.Count(e => !(cloudFiles.TryGetValue(e.RelativePath, out var c) && Manifest.SameFile(e, c)));
        ReportProgress(SyncProgress.Uploading, 0, toCopy, force: true);
        foreach (var entry in local.Manifest.Entries)
        {
            if (cloudFiles.TryGetValue(entry.RelativePath, out var existing) && Manifest.SameFile(entry, existing))
                continue;
            ReportProgress(SyncProgress.Uploading, copied, toCopy);
            var source = PathUtil.FromRelative(LocalAccount, entry.RelativePath);
            var target = PathUtil.FromRelative(Cloud.Account, entry.RelativePath);
            var temp = target + FolderScanner.TempSuffix;
            _fs.CopyFile(source, temp);
            _fs.MoveFile(temp, target);
            copied++;
            changedPaths.Add(entry.RelativePath);
        }

        // Mirror deletions (already backed up above).
        var toDelete = cloudScan.Manifest.Entries.Where(e => !localLookup.ContainsKey(e.RelativePath) && !_active.Excludes(e.RelativePath)).ToList();
        if (toDelete.Count > 0)
        {
            foreach (var e in toDelete) _fs.DeleteFile(PathUtil.FromRelative(Cloud.Account, e.RelativePath));
            _log.Info($"{Name}: removed {toDelete.Count} file(s) from the cloud that were deleted on this PC.");
        }
        foreach (var temp in cloudScan.TempFiles.Where(t => t.EndsWith(FolderScanner.TempSuffix, StringComparison.OrdinalIgnoreCase)
                                                            || t.EndsWith(ProductInfo.Legacy.TempSuffix, StringComparison.OrdinalIgnoreCase)))
            _fs.DeleteFile(PathUtil.FromRelative(Cloud.Account, temp));

        var pushedAt = _clock.UtcNow;
        new CommitFile
        {
            State = CommitState.Committed,
            CommitId = commitId,
            PushedBy = _machineName,
            PushedAtUtc = pushedAt,
            Ancestors = history,
            // What this computer leaves out stays in the cloud as other computers uploaded it.
            Files = local.Manifest.Entries.Concat(cloudScan.Manifest.Entries.Where(e => _active.Excludes(e.RelativePath)))
                .OrderBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase).ToList(),
        }.Write(_fs, Cloud.CommitFile);
        if (_fs.FileExists(Cloud.LegacyCommitFile)) _fs.DeleteFile(Cloud.LegacyCommitFile); // superseded by the file just written
        EndProgress();

        State.Joined = true;
        State.PendingPush = false;
        State.PullAfterQuickQuit = false;
        State.LastPushUtc = pushedAt;
        State.LastCommitId = commitId;
        State.LastCommitAtUtc = pushedAt;
        State.CloudFolder = Cloud.VersionRoot;
        State.LocalManifest = local.Manifest;
        State.Conflict = null;
        ClearError();
        Save();
        _log.Info($"{Name}: pushed settings to the cloud ({copied} changed of {local.Manifest.Count} files).");
        changedPaths.AddRange(toDelete.Select(e => e.RelativePath));
        if (changedPaths.Count > 0) Record(ActivityEntry.ForFiles(pushedAt, Name, ActivityKind.Uploaded, changedPaths));
        Devices.Write(_fs, Cloud, _machineName, "Uploaded", pushedAt);
        SetIdle();
        return SyncOutcome.Pushed;
    }


    // ------------------------------------------------------------------ pull

    private SyncOutcome Pull(CloudSnapshot cloud, bool force, string reason, Func<string, bool>? only = null)
    {
        try { return PullFiles(cloud, force, reason, only); }
        finally { EndProgress(); }
    }

    private SyncOutcome PullFiles(CloudSnapshot cloud, bool force, string reason, Func<string, bool>? only)
    {
        if (cloud.Readiness != CloudReadiness.Ready)
        {
            if (cloud.Readiness is CloudReadiness.Missing or CloudReadiness.Empty)
                return Refuse("The cloud copy is empty, so it was not downloaded over this PC's settings.");
            SetStatus(SyncStatus.WaitingForCloud, cloud.Problem ?? $"Waiting for {Cloud.ProviderName}");
            return SyncOutcome.Waiting;
        }
        if (!force && State.PendingPush)
            return SyncOutcome.Waiting;

        SetStatus(SyncStatus.Syncing, "Downloading settings");
        // Only what this computer syncs (and, when switching something back on, only that).
        bool Wanted(string path) => only == null || only(path);
        var files = _active.Keep(cloud.Files);
        var localScan = ScanLocal();
        var localFiles = localScan.Manifest.ToLookup();

        // Only what differs is written: the cloud files that are new or changed, and the local files the cloud no
        // longer has are removed. Unchanged files aren't touched (no SSD writes, no Drive downloads).
        var cloudLookup = files.ToLookup();
        var changed = files.Entries.Where(e => Wanted(e.RelativePath) && !(localFiles.TryGetValue(e.RelativePath, out var l) && Manifest.SameFile(e, l))).ToList();
        // Switching something back on never deletes: files only this computer has are uploaded by the next sync.
        var removed = only != null ? [] : localScan.Manifest.Entries.Where(l => !cloudLookup.ContainsKey(l.RelativePath)).ToList();
        var atRisk = localScan.Manifest.Entries
            .Where(l => Wanted(l.RelativePath) && (cloudLookup.TryGetValue(l.RelativePath, out var c) ? !Manifest.SameFile(l, c) : only == null))
            .ToList();

        // Back up exactly the local files about to be replaced or removed.
        BackupInfo? backup = null;
        if (atRisk.Count > 0)
        {
            backup = _backups.CreateFromFiles(Name, LocalAccount, atRisk, reason + BackupStore.ChangesSuffix);
            if (backup.Reused) LogOnce($"{Name}: this PC's files about to change are unchanged since the backup {backup.Path}, so they weren't copied again.");
            else _log.Info($"{Name}: backed up this PC's settings that are about to change ({atRisk.Count} file(s), {backup.Path}).");
        }

        // 1. Download the changed files next to WTF\Account and check each one arrived whole.
        var staging = FreeAside(LocalAccount + StagingSuffix);
        _fs.CreateDirectory(staging);
        int fetched = 0;
        ReportProgress(SyncProgress.Downloading, 0, changed.Count, force: true);
        foreach (var entry in changed)
        {
            ReportProgress(SyncProgress.Downloading, fetched++, changed.Count);
            var target = PathUtil.FromRelative(staging, entry.RelativePath);
            _fs.CopyFile(PathUtil.FromRelative(Cloud.Account, cloud.StoredAs.GetValueOrDefault(entry.RelativePath, entry.RelativePath)), target);
            var copiedSize = _fs.GetFileInfo(target).Size;
            if (copiedSize != entry.Size)
            {
                RemoveLeftover(staging);
                SetStatus(SyncStatus.WaitingForCloud, $"A file was still downloading from {Cloud.ProviderName}");
                _log.Warn($"{Name}: '{entry.RelativePath}' was {copiedSize} bytes, expected {entry.Size}. Pull postponed.");
                return SyncOutcome.Waiting;
            }
        }

        if (_isGameRunning())
        {
            RemoveLeftover(staging);
            _log.Warn($"{Name}: the game started during the download, so the pull was cancelled. Nothing on this PC changed.");
            SetStatus(SyncStatus.GameRunning, "Game running");
            _wasRunning = true;
            return SyncOutcome.Cancelled;
        }

        // 2. Move them into place (a rename on the same disk: no second copy), and remove what the cloud dropped.
        //    If a file is in use (the game started), everything already changed is put back from the backup.
        var applied = new List<ManifestEntry>();
        var deleted = new List<ManifestEntry>();
        try
        {
            _fs.CreateDirectory(LocalAccount);
            foreach (var entry in changed)
            {
                var target = PathUtil.FromRelative(LocalAccount, entry.RelativePath);
                var parent = PathUtil.Parent(target);
                if (parent != null) _fs.CreateDirectory(parent);
                _fs.MoveFile(PathUtil.FromRelative(staging, entry.RelativePath), target);
                applied.Add(entry);
            }
            foreach (var entry in removed)
            {
                _fs.DeleteFile(PathUtil.FromRelative(LocalAccount, entry.RelativePath));
                deleted.Add(entry);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            UndoPartialPull(applied, deleted, localFiles, backup);
            RemoveLeftover(staging);
            _log.Warn($"{Name}: settings files were in use (did the game start?), so the pull was undone. Nothing on this PC changed.");
            SetStatus(SyncStatus.Idle, "Pull undone: files were in use");
            return SyncOutcome.Cancelled;
        }
        RemoveLeftover(staging);

        if (cloud.Commit == null && Cloud.IsSafeWriteTarget(out _))
        {
            // Adopted data InterfaceSync 2.0 didn't write (v1.1): describe it with a commit file so every PC
            // reads it the same way from now on. The id is the same content hash other PCs already hold.
            new CommitFile
            {
                State = CommitState.Committed,
                CommitId = cloud.CommitId!,
                PushedBy = $"{_machineName} (adopted existing data)",
                PushedAtUtc = _clock.UtcNow,
                Files = cloud.Files!.Entries,
            }.Write(_fs, Cloud.CommitFile);
            _log.Info($"{Name}: the existing cloud settings (no {ProductInfo.Name} commit file, e.g. from v1.1) were used, and a commit file was written for them.");
        }

        State.LastPullUtc = _clock.UtcNow;
        if (only != null)
        {
            // Just the files switched back on: the rest stays as it was (including a pending upload).
            var after = ScanLocal().Manifest.Entries.Where(e => only(e.RelativePath) && cloudLookup.ContainsKey(e.RelativePath));
            var kept = (State.LocalManifest?.Entries ?? []).Where(e => !only(e.RelativePath) && !_active.Excludes(e.RelativePath));
            State.LocalManifest = new Manifest { Entries = kept.Concat(after).OrderBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase).ToList() };
            ClearError();
            Save();
            var back = changed.Concat(removed).Select(e => e.RelativePath).ToList();
            _log.Info($"{Name}: now syncing {(back.Count > 0 ? SettingsItem.Summarize(back) : "what you switched back on")} again; downloaded the cloud's copy ({back.Count} file(s)).");
            if (back.Count > 0) Record(ActivityEntry.ForFiles(_clock.UtcNow, Name, ActivityKind.Downloaded, back, cloud.Commit?.PushedBy is { Length: > 0 } w && w != _machineName ? w : null));
            SetIdle();
            return SyncOutcome.Pulled;
        }
        State.Joined = true;
        State.PendingPush = false;
        State.PullAfterQuickQuit = false;
        State.LastCommitId = cloud.CommitId;
        State.LastCommitAtUtc = cloud.Commit?.PushedAtUtc;
        State.CloudFolder = Cloud.VersionRoot;
        State.LocalManifest = ScanLocal().Manifest;
        State.Conflict = null;
        ClearError();
        Save();
        var from = cloud.Commit?.PushedBy is { Length: > 0 } by ? $" from {by}" : "";
        _log.Info($"{Name}: pulled settings{from} ({files.Count} files).");
        var pulledPaths = changed.Concat(removed).Select(e => e.RelativePath).ToList();
        Devices.Write(_fs, Cloud, _machineName, "Downloaded", State.LastPullUtc.Value);
        if (pulledPaths.Count > 0)
            Record(ActivityEntry.ForFiles(_clock.UtcNow, Name, ActivityKind.Downloaded, pulledPaths,
                cloud.Commit?.PushedBy is { Length: > 0 } who && who != _machineName ? who : null));
        SetIdle();
        return SyncOutcome.Pulled;
    }

    // ------------------------------------------------------------------ conflicts

    private SyncOutcome RaiseConflict(FolderScan local, CloudSnapshot cloud, string reason, bool missedOurs = false)
    {
        var backup = _backups.Create(Name, Cloud.Account, "cloud-copy-conflict");
        State.Conflict = new ConflictInfo
        {
            DetectedUtc = _clock.UtcNow,
            Reason = reason,
            LocalNewestUtc = local.Manifest.NewestUtc,
            CloudNewestUtc = cloud.Files?.NewestUtc,
            CloudPushedBy = cloud.Commit?.PushedBy,
            LocalMachine = _machineName,
            CloudCommitId = cloud.CommitId,
            CloudBackupPath = backup?.Path,
            MissedOurs = missedOurs,
            Mixed = missedOurs && cloud.Readiness == CloudReadiness.Incomplete,
        };
        Save();
        Record(new ActivityEntry
        {
            Utc = _clock.UtcNow, Version = Name, Kind = ActivityKind.Conflict, Computer = cloud.Commit?.PushedBy,
            Summary = "Settings changed on two computers",
        });
        _log.Warn($"{Name}: {reason} This PC's settings were kept; the cloud copy was saved to {backup?.Path ?? "(nothing to save)"}. Choose which to keep in the status window.");
        SetStatus(SyncStatus.NeedsAttention, "Choose which settings to keep");
        return SyncOutcome.Conflict;
    }

    /// <summary>The player's answer to a conflict. The game must be closed.</summary>
    public SyncOutcome ResolveConflict(KeepChoice keep)
    {
        lock (_gate)
        {
            if (_isGameRunning()) return Refuse("Close the game before choosing which settings to keep.");
            return Guard(() =>
            {
                var cloud = ReadCloud();
                if (keep == KeepChoice.Local)
                {
                    _log.Info($"{Name}: you chose to keep this PC's settings. Uploading them.");
                    _active = (State.AppliedRules ?? SyncRules.None).Union(Rules);
                    return Push(ScanLocal(), cloud, force: true);
                }
                _active = (State.AppliedRules ?? SyncRules.None).Union(Rules);
                if (State.Conflict is { Mixed: true } && cloud.Readiness == CloudReadiness.Incomplete) return TakeTheirChanges(cloud);
                _log.Info($"{Name}: you chose to keep the cloud settings. Downloading them (this PC's are backed up first).");
                return Pull(cloud, force: true, reason: "before-keep-cloud");
            });
        }
    }

    /// <summary>
    /// "Keep the cloud" when the cloud holds a mix (see <see cref="ConflictInfo.Mixed"/>): the other computer's files that
    /// did arrive replace this one's (backed up first), the rest stays, and the whole set is uploaded so the cloud's
    /// list and files agree again.
    /// </summary>
    private SyncOutcome TakeTheirChanges(CloudSnapshot cloud)
    {
        var by = cloud.Commit!.PushedBy;
        _log.Info($"{Name}: you chose {by}'s settings. Its files that reached the cloud are downloaded (this PC's are backed up first); " +
                  $"the {cloud.Awaited.Count} that never did stay as they are on this PC.");
        var merged = ScanLocal().Manifest.ToLookup();
        foreach (var e in _active.Keep(cloud.Files).Entries)
            if (!cloud.Awaited.ContainsKey(e.RelativePath)) merged[e.RelativePath] = e;
        var arrived = new CloudSnapshot
        {
            Readiness = CloudReadiness.Ready, Commit = cloud.Commit, CommitId = cloud.CommitId, StoredAs = cloud.StoredAs,
            Files = new Manifest { Entries = merged.Values.OrderBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase).ToList() },
        };
        var outcome = Pull(arrived, force: true, reason: "before-keep-cloud");
        return outcome == SyncOutcome.Pulled ? Push(ScanLocal(), ReadCloud(), force: true) : outcome;
    }

    /// <summary>Puts back what a failed pull already changed: the backed-up originals, and removes files it added.</summary>
    private void UndoPartialPull(List<ManifestEntry> applied, List<ManifestEntry> deleted, Dictionary<string, ManifestEntry> before, BackupInfo? backup)
    {
        foreach (var entry in applied.Concat(deleted))
        {
            var target = PathUtil.FromRelative(LocalAccount, entry.RelativePath);
            try
            {
                if (before.ContainsKey(entry.RelativePath) && backup != null)
                    _fs.CopyFile(PathUtil.FromRelative(backup.Path, entry.RelativePath), target);
                else if (!before.ContainsKey(entry.RelativePath))
                    _fs.DeleteFile(target);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log.Warn($"{Name}: couldn't put back '{entry.RelativePath}' ({e.Message}). Its original is in {backup?.Path}.");
            }
        }
    }

    // ------------------------------------------------------------------ snapshots

    /// <summary>Saves a named copy of this computer's settings for this game version (kept until deleted).</summary>
    public BackupInfo? SaveSnapshot(string name)
    {
        lock (_gate)
        {
            var snap = _backups.CreateSnapshot(Name, LocalAccount, name);
            if (snap == null)
            {
                _log.Warn($"{Name}: there are no settings to save in a snapshot yet.");
                return null;
            }
            _log.Info($"{Name}: saved the snapshot \"{snap.SnapshotName}\" ({snap.FileCount} files, {snap.Path}).");
            Record(new ActivityEntry { Utc = snap.CreatedUtc, Version = Name, Kind = ActivityKind.Snapshot, Name = snap.SnapshotName,
                Summary = $"Saved the snapshot \"{snap.SnapshotName}\"", FileCount = snap.FileCount });
            return snap;
        }
    }

    /// <summary>
    /// Called with the game's version from Battle.net (at start and whenever the game starts). The first time a new
    /// version is seen, the settings are copied as they were, so an update that resets or breaks them can be undone.
    /// </summary>
    public BackupInfo? NoteClientVersion(string? clientVersion)
    {
        if (string.IsNullOrWhiteSpace(clientVersion)) return null;
        lock (_gate)
        {
            var previous = State.LastClientVersion;
            if (string.Equals(previous, clientVersion, StringComparison.OrdinalIgnoreCase)) return null;
            BackupInfo? snap = null;
            if (previous != null)
            {
                try { snap = _backups.CreateGameUpdateSnapshot(Name, LocalAccount, clientVersion); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    _log.Warn($"{Name}: the game was updated to {clientVersion}, but its settings couldn't be copied ({e.Message}).");
                    return null;   // try again next time
                }
                if (snap != null)
                {
                    _log.Info($"{Name}: the game was updated ({previous} → {clientVersion}). Saved a copy of the settings first ({snap.Path}).");
                    Record(new ActivityEntry { Utc = snap.CreatedUtc, Version = Name, Kind = ActivityKind.GameUpdated, Name = clientVersion,
                        Summary = $"Game updated to {clientVersion}: saved a copy of the settings", FileCount = snap.FileCount });
                }
            }
            State.LastClientVersion = clientVersion;
            TrySave();
            return snap;
        }
    }

    // ------------------------------------------------------------------ clean-up

    /// <summary>
    /// Deletes this computer's settings files of addons that aren't installed, after backing them up. They are left
    /// out of syncing, so nothing in the cloud changes (another computer may use those addons). The game must be closed.
    /// </summary>
    public CleanUpResult RemoveUninstalledAddonSettings()
    {
        lock (_gate)
        {
            if (_isGameRunning()) return new(null, [], 0, 0, "Close the game first.");
            if (Rules.InstalledAddons == null) return new(null, [], 0, 0, "The AddOns folder couldn't be read, or addons that aren't installed are synced.");
            var files = FolderScanner.Scan(_fs, LocalAccount).Manifest.Entries
                .Where(e => SettingsItem.Parse(e.RelativePath).Addon is { } a && Rules.NotInstalled(a)).ToList();
            if (files.Count == 0) return new(null, [], 0, 0);
            var addons = files.Select(e => SettingsItem.Parse(e.RelativePath).Addon!).Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase).ToList();
            var backup = _backups.CreateFromFiles(Name, LocalAccount, files, "before-cleanup" + BackupStore.ChangesSuffix);
            int removed = 0;
            foreach (var f in files)
            {
                try { _fs.DeleteFile(PathUtil.FromRelative(LocalAccount, f.RelativePath)); removed++; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    _log.Warn($"{Name}: couldn't remove '{f.RelativePath}' ({e.Message}).");
                }
            }
            long bytes = files.Sum(f => f.Size);
            _log.Info($"{Name}: removed {removed} settings file(s) of {addons.Count} addon(s) that aren't installed ({string.Join(", ", addons)}); " +
                      $"backed up to {backup.Path}. The cloud copies were left alone.");
            Record(ActivityEntry.ForFiles(_clock.UtcNow, Name, ActivityKind.CleanedUp, files.Select(f => f.RelativePath).ToList()));
            return new(backup, addons, removed, bytes);
        }
    }

    // ------------------------------------------------------------------ restore

    /// <summary>
    /// Puts this game version's settings back as they were when <paramref name="backup"/> was made, then uploads them.
    /// A whole-folder backup replaces the settings with that copy. A changed-files backup puts its files back, after
    /// the newer changed-files backups of the same kind (newest first), so every file returns to how it was at that
    /// moment. Only files that differ are written, and the current versions of those are backed up first.
    /// </summary>
    public SyncOutcome RestoreBackup(BackupInfo backup)
    {
        lock (_gate)
        {
            if (_isGameRunning()) return Refuse("Close the game before restoring a backup.");
            return Guard(() =>
            {
                if (FolderScanner.AllFiles(_fs, backup.Path).Count == 0) return Refuse("That backup is empty.");

                // What each file should become: relative path → (backup folder holding it, its entry there).
                var target = new Dictionary<string, (string root, ManifestEntry entry)>(StringComparer.OrdinalIgnoreCase);
                if (!backup.Partial)
                    foreach (var e in FolderScanner.Scan(_fs, backup.Path).Manifest.Entries) target[e.RelativePath] = (backup.Path, e);
                else
                {
                    bool cloudKind = BackupStore.IsCloudReason(backup.Reason);
                    var chain = _backups.List(Name)
                        .Where(b => b.Partial && BackupStore.IsCloudReason(b.Reason) == cloudKind && b.CreatedUtc > backup.CreatedUtc)
                        .OrderByDescending(b => b.CreatedUtc)
                        .Append(backup);                                       // the chosen one last, so it has the final say
                    foreach (var b in chain)                                   // newest first; older ones override
                        foreach (var e in FolderScanner.Scan(_fs, b.Path).Manifest.Entries) target[e.RelativePath] = (b.Path, e);
                }

                var current = FolderScanner.Scan(_fs, LocalAccount).Manifest.ToLookup();
                var writes = target.Where(t => !(current.TryGetValue(t.Key, out var c) && Manifest.SameFile(c, t.Value.entry))).ToList();
                var removes = backup.Partial ? [] : current.Values.Where(c => !target.ContainsKey(c.RelativePath)).ToList();
                if (writes.Count == 0 && removes.Count == 0)
                {
                    _log.Info($"{Name}: the settings already match the backup from {backup.CreatedUtc.ToLocalTime():g}; nothing to restore.");
                    return SyncOutcome.NothingToDo;
                }

                var atRisk = current.Values.Where(c => removes.Contains(c) || writes.Any(w => w.Key.Equals(c.RelativePath, StringComparison.OrdinalIgnoreCase))).ToList();
                BackupInfo? before = atRisk.Count > 0 ? _backups.CreateFromFiles(Name, LocalAccount, atRisk, "before-restore" + BackupStore.ChangesSuffix) : null;

                var staging = FreeAside(LocalAccount + StagingSuffix);
                _fs.CreateDirectory(staging);
                foreach (var (rel, (root, _)) in writes)
                    _fs.CopyFile(PathUtil.FromRelative(root, rel), PathUtil.FromRelative(staging, rel));
                var applied = new List<ManifestEntry>();
                var deleted = new List<ManifestEntry>();
                try
                {
                    _fs.CreateDirectory(LocalAccount);
                    foreach (var (rel, (_, entry)) in writes)
                    {
                        var dest = PathUtil.FromRelative(LocalAccount, rel);
                        if (PathUtil.Parent(dest) is { } parent) _fs.CreateDirectory(parent);
                        _fs.MoveFile(PathUtil.FromRelative(staging, rel), dest);
                        applied.Add(entry);
                    }
                    foreach (var entry in removes)
                    {
                        _fs.DeleteFile(PathUtil.FromRelative(LocalAccount, entry.RelativePath));
                        deleted.Add(entry);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    UndoPartialPull(applied, deleted, current, before);
                    RemoveLeftover(staging);
                    return Refuse($"Some settings files were in use (is the game open?), so the restore was undone: {e.Message}");
                }
                RemoveLeftover(staging);

                State.PendingPush = true;
                Save();
                Record(ActivityEntry.ForFiles(_clock.UtcNow, Name, ActivityKind.Restored,
                    writes.Select(w => w.Key).Concat(removes.Select(r => r.RelativePath)).ToList()));
                _log.Info($"{Name}: restored the settings from {backup.CreatedUtc.ToLocalTime():g} ({writes.Count} file(s) put back" +
                          (removes.Count > 0 ? $", {removes.Count} removed" : "") + $"; the replaced ones were saved to {before?.Path ?? "nowhere: none"}).");
                return Evaluate(manual: true);
            });
        }
    }

    // ------------------------------------------------------------------ cloud state

    internal enum CloudReadiness { Missing, Empty, Writing, Incomplete, OnlineOnly, Ready, Stale }

    internal sealed class CloudSnapshot
    {
        public CloudReadiness Readiness { get; init; }
        public CommitFile? Commit { get; init; }
        public string? CommitId { get; init; }
        public Manifest? Files { get; init; }
        public string? Problem { get; init; }

        /// <summary>Listed files that aren't in the cloud folder as listed: what is there instead (null: nothing).</summary>
        public SortedDictionary<string, ManifestEntry?> Awaited { get; init; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Listed files found under a cloud app's duplicate name ("Name (1).lua"): where they really are.</summary>
        public Dictionary<string, string> StoredAs { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Two computers that each created the same file leave two files of one name in Google Drive, shown as "Name.lua"
    /// and "Name (1).lua", and which gets which name differs per computer. The one matching the upload is the right one.
    /// </summary>
    private string? DuplicateHolding(ManifestEntry wanted, FolderScan scan)
    {
        var path = wanted.RelativePath;
        foreach (var copy in scan.ConflictCopies)
        {
            if (!path.Equals(GoogleDriveProvider.OriginalName(copy), StringComparison.OrdinalIgnoreCase)) continue;
            var info = _fs.GetFileInfo(PathUtil.FromRelative(Cloud.Account, copy));
            if (!info.IsOnlineOnly && Manifest.SameFile(new ManifestEntry(path, info.Size, info.LastWriteUtc), wanted)) return copy;
        }
        return null;
    }

    internal CloudSnapshot ReadCloud()
    {
        var commit = CommitFile.TryRead(_fs, Cloud.CommitFile) ?? CommitFile.TryRead(_fs, Cloud.LegacyCommitFile);
        var scan = FolderScanner.Scan(_fs, Cloud.Account);

        if (commit == null)
        {
            // Legacy (v1.1) data or a cloud folder never written by 2.0.
            if (scan.Exists && OtherPcsCommit() is { } elsewhere)
                return new CloudSnapshot
                {
                    Readiness = CloudReadiness.Stale,
                    Problem = $"This PC's copy of the {Cloud.ProviderName} folder looks out of date: {Cloud.Account} has no sync record, " +
                              $"but {elsewhere.PushedBy} has synced into {elsewhere.Where}. Make sure {Cloud.ProviderName} is running and fully " +
                              "synced on this PC, then sync again. Nothing was changed.",
                };
            if (!scan.Exists) return new CloudSnapshot { Readiness = CloudReadiness.Missing };
            if (scan.Manifest.IsEmpty)
            {
                // "Has data" means any file at all. A folder holding only Drive conflict copies or temp files
                // is never treated as empty (it would be uploaded over); the player is asked to look.
                int anyFiles = FolderScanner.AllFiles(_fs, Cloud.Account).Count;
                return anyFiles == 0
                    ? new CloudSnapshot { Readiness = CloudReadiness.Empty }
                    : new CloudSnapshot
                    {
                        Readiness = CloudReadiness.Incomplete,
                        Problem = $"{Cloud.Account} holds only {Cloud.ProviderName} conflict copies or temporary files ({anyFiles}); check that folder",
                    };
            }
            if (scan.TempFiles.Count > 0)
                return new CloudSnapshot { Readiness = CloudReadiness.Incomplete, Problem = $"{Cloud.ProviderName} is still transferring files" };
            if (scan.OnlineOnly.Count > 0)
                return OnlineOnly(scan.OnlineOnly.Count);
            return new CloudSnapshot
            {
                Readiness = CloudReadiness.Ready,
                CommitId = LegacyId(scan.Manifest),
                Files = scan.Manifest,
            };
        }

        if (commit.State == CommitState.Writing)
            return new CloudSnapshot
            {
                Readiness = CloudReadiness.Writing, Commit = commit, CommitId = commit.CommitId,
                Problem = $"{commit.PushedBy} is uploading settings",
            };

        var files = commit.ToManifest();
        if (files.IsEmpty) return new CloudSnapshot { Readiness = CloudReadiness.Empty, Commit = commit, CommitId = commit.CommitId };

        var present = scan.Manifest.ToLookup();
        var notYet = new List<string>();
        var awaited = new SortedDictionary<string, ManifestEntry?>(StringComparer.OrdinalIgnoreCase);
        var storedAs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in files.Entries)
        {
            bool there = present.TryGetValue(e.RelativePath, out var p);
            if (there && Manifest.SameFile(p!, e)) continue;
            if (DuplicateHolding(e, scan) is { } copy) { storedAs[e.RelativePath] = copy; continue; }
            if (there && p!.Size == e.Size) continue;
            awaited[e.RelativePath] = p;
            if (!there)
                notYet.Add(scan.Links.Contains(e.RelativePath, StringComparer.OrdinalIgnoreCase)
                    ? $"{e.RelativePath} (skipped: it is a link)"
                    : scan.ConflictCopies.Contains(e.RelativePath, StringComparer.OrdinalIgnoreCase)
                        ? $"{e.RelativePath} (looks like a conflict copy)"
                        : $"{e.RelativePath} (not there yet)");
            else
                notYet.Add($"{e.RelativePath} ({p!.Size} bytes, expected {e.Size})");
        }
        int missing = notYet.Count;
        if (missing > 0)
        {
            // Once per upload: which files, and why, so a wait that never ends can be told from a slow download.
            LogOnce($"{Name}: waiting for {missing} file(s) of {commit.PushedBy}'s upload {commit.CommitId} to arrive in {Cloud.Account}: " +
                    string.Join("; ", notYet.Take(10)) + (missing > 10 ? $"; and {missing - 10} more" : ""));
            return new CloudSnapshot
            {
                Readiness = CloudReadiness.Incomplete, Commit = commit, CommitId = commit.CommitId, Files = files, Awaited = awaited, StoredAs = storedAs,
                Problem = $"{Cloud.ProviderName} is still downloading {missing} file(s) from {commit.PushedBy}",
            };
        }

        var wanted = new HashSet<string>(files.Entries.Select(e => e.RelativePath), StringComparer.OrdinalIgnoreCase);
        int onlineOnly = scan.OnlineOnly.Count(wanted.Contains);
        if (onlineOnly > 0)
        {
            var s = OnlineOnly(onlineOnly);
            return new CloudSnapshot { Readiness = s.Readiness, Commit = commit, CommitId = commit.CommitId, Files = files, Problem = s.Problem };
        }

        return new CloudSnapshot { Readiness = CloudReadiness.Ready, Commit = commit, CommitId = commit.CommitId, Files = files, StoredAs = storedAs };
    }

    /// <summary>Another PC's commit file anywhere in the app's cloud folders (current or earlier name), if any.</summary>
    private (string PushedBy, string Where)? OtherPcsCommit()
    {
        var roots = new[] { Cloud.AppRoot }
            .Concat(ProductInfo.Legacy.CloudFolderNames.Select(n => PathUtil.Join(Cloud.MyDrive, n)))
            .Where(_fs.DirectoryExists);
        foreach (var root in roots)
            foreach (var versionDir in _fs.EnumerateDirectories(root))
                foreach (var name in new[] { CloudLayout.CommitFileName, ProductInfo.Legacy.CommitFileName })
                {
                    var c = CommitFile.TryRead(_fs, PathUtil.Join(versionDir, name));
                    if (c != null && c.PushedBy.Length > 0 && !c.PushedBy.StartsWith(_machineName, StringComparison.OrdinalIgnoreCase))
                        return (c.PushedBy, versionDir);
                }
        return null;
    }

    private CloudSnapshot OnlineOnly(int count) => new()
    {
        Readiness = CloudReadiness.OnlineOnly,
        Problem = $"{count} file(s) are online-only. {Cloud.KeepOfflineHint}",
    };

    private static string LegacyId(Manifest m)
    {
        var sb = new StringBuilder();
        foreach (var e in m.Entries)
            sb.Append(e.RelativePath.ToUpperInvariant()).Append('|').Append(e.Size).Append('|')
              .Append(e.LastWriteUtc.Ticks / TimeSpan.TicksPerSecond / 2).Append('\n');
        return "legacy-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..16];
    }

    private static string NewCommitId() => Guid.NewGuid().ToString("N");

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// A free name for a staging or set-aside folder next to WTF\Account. A leftover from an earlier
    /// attempt is removed if possible; if Windows won't let go of it, a numbered name is used instead,
    /// so a stuck leftover can never block syncing.
    /// </summary>
    private string FreeAside(string preferred)
    {
        // Sweep every leftover of this kind ("...-old", "...-old-2", ...) from earlier attempts.
        var parent = PathUtil.Parent(preferred);
        var baseName = PathUtil.Name(preferred);
        if (parent != null && _fs.DirectoryExists(parent))
            foreach (var dir in _fs.EnumerateDirectories(parent).ToList())
            {
                var name = PathUtil.Name(dir);
                if (name.Equals(baseName, StringComparison.OrdinalIgnoreCase) ||
                    (name.StartsWith(baseName + "-", StringComparison.OrdinalIgnoreCase) && int.TryParse(name[(baseName.Length + 1)..], out _)))
                    RemoveLeftover(dir);
            }
        if (!_fs.DirectoryExists(preferred)) return preferred;
        for (int i = 2; ; i++)
        {
            var candidate = $"{preferred}-{i}";
            if (!_fs.DirectoryExists(candidate)) return candidate;
        }
    }

    /// <summary>Deletes a leftover folder; on failure logs it and carries on (its contents are in the backup store).</summary>
    private void RemoveLeftover(string folder)
    {
        try
        {
            _fs.DeleteDirectory(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"{Name}: couldn't remove the leftover folder {folder} ({e.Message}). It isn't used by the game; " +
                      "it will be tried again next time, or you can delete it yourself.");
        }
    }

    private SyncOutcome Guard(Func<SyncOutcome> action)
    {
        try
        {
            return action();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            State.PendingPush = State.PendingPush || State.Joined;
            State.LastError = e.Message;
            State.LastErrorUtc = _clock.UtcNow;
            TrySave();
            var message = $"{Name}: sync failed: {e.Message} It will be retried automatically.";
            if (message != _lastLoggedProblem) _log.Error(message);
            _lastLoggedProblem = message;
            SetStatus(SyncStatus.Error, "Sync failed, retrying: " + e.Message);
            return SyncOutcome.Failed;
        }
    }

    private SyncOutcome Refuse(string reason)
    {
        var message = $"{Name}: {reason}";
        if (message != _lastLoggedProblem) _log.Warn(message);
        _lastLoggedProblem = message;
        State.LastError = reason;
        State.LastErrorUtc = _clock.UtcNow;
        Save();
        SetStatus(SyncStatus.NeedsAttention, reason);
        return SyncOutcome.Refused;
    }

    private readonly HashSet<string> _reportedConflictCopies = new(StringComparer.OrdinalIgnoreCase);

    private void ReportConflictCopies(FolderScan scan, string where)
    {
        var fresh = scan.ConflictCopies.Where(_reportedConflictCopies.Add).ToList();
        if (fresh.Count > 0)
            _log.Warn($"{Name}: found {fresh.Count} cloud conflict copies in {where} (not synced): {string.Join(", ", fresh.Take(5))}{(fresh.Count > 5 ? ", ..." : "")}");
    }

    private readonly HashSet<string> _loggedOnce = [];

    /// <summary>Logs a message once until the next successful sync, so retries don't repeat it every poll.</summary>
    private void LogOnce(string message)
    {
        if (_loggedOnce.Add(message)) _log.Info(message);
    }

    private void ClearError()
    {
        _loggedOnce.Clear();
        State.LastError = null;
        State.LastErrorUtc = null;
        _lastLoggedProblem = null;
    }

    private void SetIdle() => SetStatus(SyncStatus.Idle, "In sync");

    private void SetStatus(SyncStatus status, string text)
    {
        Status = status;
        StatusText = text;
    }

    private void Save() => _states.Save(Name, State);

    private void TrySave()
    {
        try { Save(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
