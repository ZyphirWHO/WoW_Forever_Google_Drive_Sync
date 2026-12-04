using InterfaceSync.Core.Localization;
using InterfaceSync.Core.Sync;

namespace InterfaceSync.Core.Service;

/// <summary>Plain-words result of one version's first sync, shared by the Windows and Mac setup windows.</summary>
public static class FirstSyncReport
{
    /// <param name="computer">"PC" on Windows, "Mac" on macOS.</param>
    public static (string text, bool problem) Describe(VersionSync w, SyncOutcome outcome, bool firstSync, string computer = "PC")
    {
        bool mac = computer == "Mac";
        var cloud = w.Cloud.ProviderName;
        return outcome switch
        {
            SyncOutcome.Pushed when firstSync => (mac
                ? L.F("Done. {0} had no settings for this version yet, so this Mac's were uploaded.", cloud)
                : L.F("Done. {0} had no settings for this version yet, so this PC's were uploaded.", cloud), false),
            SyncOutcome.Pushed => (mac ? L.F("Done. This Mac's settings were uploaded to {0}.", cloud) : L.F("Done. This PC's settings were uploaded to {0}.", cloud), false),
            SyncOutcome.Pulled when firstSync => (mac
                ? L.F("Done. The settings already in {0} were copied to this Mac (this Mac's previous settings are backed up).", cloud)
                : L.F("Done. The settings already in {0} were copied to this PC (this PC's previous settings are backed up).", cloud), false),
            SyncOutcome.Pulled => (mac ? L.F("Done. Newer settings from {0} were copied to this Mac.", cloud) : L.F("Done. Newer settings from {0} were copied to this PC.", cloud), false),
            SyncOutcome.NothingToDo => (w.Status == SyncStatus.Idle && w.StatusText.StartsWith("Nothing", StringComparison.Ordinal)
                ? L.T(w.StatusText) : L.T("Done. Already in sync."), false),
            SyncOutcome.Waiting when w.Status == SyncStatus.GameRunning =>
                (L.T("Waiting: this game is running. It will sync after you close it."), false),
            SyncOutcome.Waiting => (L.F("Waiting: {0}. It will sync on its own when ready.", L.T(w.StatusText)), false),
            SyncOutcome.Busy => (L.T("Will sync in the background in a moment."), false),
            SyncOutcome.Conflict => (L.T("Needs your choice: settings changed in two places. Open the status window to choose."), true),
            _ => (L.F("Problem: {0}", string.IsNullOrEmpty(w.StatusText) ? w.State.LastError : L.T(w.StatusText)), true),
        };
    }
}
