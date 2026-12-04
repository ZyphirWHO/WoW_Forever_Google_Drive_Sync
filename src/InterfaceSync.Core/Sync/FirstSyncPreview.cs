namespace InterfaceSync.Core.Sync;

/// <summary>What a version's first sync would find, shown in the setup window before anything is copied.</summary>
public sealed record FirstSyncPreview(
    string Version,
    string ProviderName,
    bool AlreadySynced,
    bool CloudHasData,
    string? CloudFrom,
    DateTime? CloudNewestUtc,
    DateTime? LocalNewestUtc,
    string? StaleProblem)
{
    /// <summary>The newer copy is suggested; with no cloud data there is nothing to choose.</summary>
    public Settings.FirstSyncChoice Suggested =>
        LocalNewestUtc != null && (CloudNewestUtc == null || LocalNewestUtc > CloudNewestUtc + Manifest.TimeTolerance)
            ? Settings.FirstSyncChoice.UseThisComputer
            : Settings.FirstSyncChoice.UseCloud;

    /// <summary>True when setup should show the player a choice for this version.</summary>
    public bool NeedsChoice => !AlreadySynced && CloudHasData && LocalNewestUtc != null && StaleProblem == null;

    private static string When(DateTime? utc) => utc?.ToLocalTime().ToString("g", Localization.L.Culture) ?? Localization.L.T("unknown");

    /// <summary>"Use the settings already in Google Drive (from HomePC, last changed 11/18 2:56 PM). This PC's are backed up first."</summary>
    public string CloudOptionText(string computer = "PC")
    {
        bool mac = computer == "Mac";
        return CloudFrom != null
            ? mac ? Localization.L.F("Use the settings already in {0} (from {1}, last changed {2}). This Mac's are backed up first.", ProviderName, CloudFrom, When(CloudNewestUtc))
                  : Localization.L.F("Use the settings already in {0} (from {1}, last changed {2}). This PC's are backed up first.", ProviderName, CloudFrom, When(CloudNewestUtc))
            : mac ? Localization.L.F("Use the settings already in {0} (last changed {1}). This Mac's are backed up first.", ProviderName, When(CloudNewestUtc))
                  : Localization.L.F("Use the settings already in {0} (last changed {1}). This PC's are backed up first.", ProviderName, When(CloudNewestUtc));
    }

    /// <summary>"Use this PC's settings (last changed …) and replace the ones in Google Drive, which are backed up first."</summary>
    public string LocalOptionText(string computer = "PC") => computer == "Mac"
        ? Localization.L.F("Use this Mac's settings (last changed {0}) and replace the ones in {1}, which are backed up first.", When(LocalNewestUtc), ProviderName)
        : Localization.L.F("Use this PC's settings (last changed {0}) and replace the ones in {1}, which are backed up first.", When(LocalNewestUtc), ProviderName);
}
