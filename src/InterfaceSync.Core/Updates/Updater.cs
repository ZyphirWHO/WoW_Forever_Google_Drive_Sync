using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using InterfaceSync.Core.Abstractions;
using InterfaceSync.Core.Logging;
using InterfaceSync.Core.Service;

namespace InterfaceSync.Core.Updates;

public sealed record ReleaseAsset(string Name, Uri Url, long Size, string? Sha256);

public sealed record ReleaseInfo(string Version, string Tag, Uri Page, string Notes, IReadOnlyList<ReleaseAsset> Assets)
{
    /// <summary>A beta (GitHub pre-release); offered only with "Get beta versions" on.</summary>
    public bool IsPrerelease { get; init; }

    /// <summary>The Windows installer ("InterfaceSync-Setup-3.0.1.exe").</summary>
    public ReleaseAsset? WindowsInstaller => Assets.FirstOrDefault(a => a.Name.Equals($"{ProductInfo.Id}-Setup-{Version}.exe", StringComparison.OrdinalIgnoreCase));

    /// <summary>The Mac disk image for this Mac ("InterfaceSync-3.0.1-macos-arm64.dmg").</summary>
    public ReleaseAsset? MacImage(bool appleSilicon) =>
        Assets.FirstOrDefault(a => a.Name.Equals($"{ProductInfo.Id}-{Version}-macos-{(appleSilicon ? "arm64" : "x64")}.dmg", StringComparison.OrdinalIgnoreCase));
}

public enum UpdateState { NotChecked, Checking, UpToDate, Available, Downloading, Failed }

/// <summary>
/// Looks for a newer release on the project's GitHub Releases page (when the app starts, then every few hours, unless asked) and downloads
/// it. Only https downloads from GitHub are accepted, and a file is used only if its SHA-256 matches the hash
/// GitHub publishes for the release asset (or, failing that, the one in the release notes). It sends nothing about
/// the player: an anonymous request with a generic user agent.
/// </summary>
public sealed class Updater
{
    /// <summary>How often a running app looks again: it can stay open for days when it starts with the computer.</summary>
    public static readonly TimeSpan CheckEvery = TimeSpan.FromHours(4);

    /// <summary>After a check failed (no network yet at sign-in, GitHub down), how soon to try again.</summary>
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(15);

    /// <summary>Betas come often: a pop-up about a new one at most this often.</summary>
    public static readonly TimeSpan BetaReminderGap = TimeSpan.FromHours(24);

    /// <summary>A version already announced and not installed is mentioned again after this long.</summary>
    public static readonly TimeSpan RemindAgainAfter = TimeSpan.FromDays(3);

    private readonly SyncService _service;
    private readonly HttpClient _http;
    private readonly IClock _clock;
    private readonly string _current;
    private int _busy;
    private DateTime _lastAttemptUtc;

    public Updater(SyncService service, HttpClient http, IClock clock, string? currentVersion = null)
    {
        _service = service;
        _http = http;
        _clock = clock;
        _current = currentVersion ?? ProductInfo.DisplayVersion;
    }

    public UpdateState State { get; private set; } = UpdateState.NotChecked;
    public ReleaseInfo? Available { get; private set; }
    public string? Problem { get; private set; }

    /// <summary>The newest published release's version, or null when the project hasn't published one yet.</summary>
    public string? LatestPublished { get; private set; }

    /// <summary>A beta ("3.1.0-beta.69"; "-dev" for betas made before they were called that), not a published release.</summary>
    public bool IsBeta => IsBetaVersion(_current);

    public static bool IsBetaVersion(string version) =>
        version.Contains("-beta", StringComparison.OrdinalIgnoreCase) || version.Contains("-dev", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether betas are offered: the player's choice, or, if they never chose, on for someone already running a
    /// beta and off for everyone else.
    /// </summary>
    public bool GetsBetas => _service.Settings.BetaUpdates ?? IsBeta;
    public string CurrentVersion => _current;

    /// <summary>Raised (on a background thread) whenever State changes.</summary>
    public event Action? Changed;

    /// <summary>The player chose "Skip this version" for the update on offer.</summary>
    public bool IsSkipped => Available is { } r && string.Equals(r.Version, _service.Settings.SkippedVersion, StringComparison.OrdinalIgnoreCase);

    /// <summary>An update is waiting and wasn't skipped: the tray menu, panel and window mention it.</summary>
    public bool Offers => State is UpdateState.Available or UpdateState.Downloading && Available != null && !IsSkipped;

    /// <summary>
    /// Whether to announce the update with a pop-up now: a new release at once; a new beta at most once a day (betas
    /// come often); the same version again after a few days; never a skipped one.
    /// </summary>
    public bool ShouldRemind()
    {
        if (State != UpdateState.Available || Available is not { } r || IsSkipped) return false;
        var s = _service.Settings;
        var since = s.LastUpdateReminderUtc is { } t ? _clock.UtcNow - t : TimeSpan.MaxValue;
        if (!string.Equals(s.RemindedVersion, r.Version, StringComparison.OrdinalIgnoreCase))
            return !r.IsPrerelease || since >= BetaReminderGap;
        return since >= RemindAgainAfter;
    }

    /// <summary>Records that the update on offer was just announced.</summary>
    public void Reminded()
    {
        var version = Available?.Version;
        var now = _clock.UtcNow;
        _service.SavePreference(s => { s.RemindedVersion = version; s.LastUpdateReminderUtc = now; });
    }

    /// <summary>"Skip this version" (or, with false, offer it again).</summary>
    public void Skip(bool skip = true)
    {
        var version = skip ? Available?.Version : null;
        if (skip && version == null) return;
        _service.SavePreference(s => s.SkippedVersion = version);
        _service.Log.Info(skip ? $"Skipping update {version}." : "Offering the skipped update again.");
        Set(State);
    }

    /// <summary>Plain words for the status window.</summary>
    public string Describe() => State switch
    {
        UpdateState.Checking => "Checking for updates…",
        UpdateState.Available => Available!.IsPrerelease
            ? $"Beta {Available.Version} is available (you have {_current})."
            : $"Version {Available.Version} is available (you have {_current}).",
        UpdateState.Downloading => $"Downloading version {Available?.Version}…",
        UpdateState.UpToDate when GetsBetas => $"You have the newest version, betas included ({_current}).",
        UpdateState.UpToDate when LatestPublished == null => $"No release has been published on GitHub yet (you have {_current}).",
        UpdateState.UpToDate => $"You have the latest version ({_current}).",
        UpdateState.Failed => $"Couldn't check for updates: {Problem}",
        _ => _service.Settings.CheckForUpdates ? $"Version {_current}. Checks every few hours." : $"Version {_current}. Automatic checks are off.",
    };

    /// <summary>
    /// With automatic checks on: when the app starts, then every few hours. A failed check (often no network yet
    /// right after sign-in) is tried again a few minutes later, not hours later.
    /// </summary>
    public Task CheckIfDueAsync()
    {
        var s = _service.Settings;
        if (!s.CheckForUpdates) return Task.CompletedTask;
        var now = _clock.UtcNow;
        bool due = State switch
        {
            UpdateState.NotChecked => true,
            UpdateState.Checking or UpdateState.Downloading => false,
            UpdateState.Failed => now - _lastAttemptUtc >= RetryAfterFailure,
            _ => s.LastUpdateCheckUtc is not { } last || now - last >= CheckEvery,
        };
        return due ? CheckAsync() : Task.CompletedTask;
    }

    public async Task CheckAsync(CancellationToken cancel = default)
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            _lastAttemptUtc = _clock.UtcNow;
            Set(UpdateState.Checking);
            ReleaseInfo? latest;
            if (GetsBetas)
            {
                // The beta channel: the newest of the published releases and betas (pre-releases).
                var all = await ReleasesAsync(cancel).ConfigureAwait(false);
                LatestPublished = Newest(all.Where(r => !r.IsPrerelease))?.Version;
                latest = Newest(all);
            }
            else
            {
                latest = await LatestAsync(cancel).ConfigureAwait(false);
                LatestPublished = latest?.Version;
            }
            _service.SavePreference(s => s.LastUpdateCheckUtc = _clock.UtcNow);
            if (latest != null && IsNewer(latest.Version, _current))
            {
                bool first = Available?.Version != latest.Version;
                Available = latest;
                if (first) _service.Log.Info($"Update available: {ProductInfo.Name} {latest.Version} (this is {_current}).");
                Set(UpdateState.Available);
            }
            else
            {
                Available = null;
                Set(UpdateState.UpToDate);
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
        {
            Problem = e is TaskCanceledException ? "GitHub didn't answer in time" : e.Message;
            _service.Log.Info($"Update check failed: {Problem}");
            Set(UpdateState.Failed);
        }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    /// <summary>The newest published (non-pre-release) release, or null when the project has none yet.</summary>
    public async Task<ReleaseInfo?> LatestAsync(CancellationToken cancel = default)
    {
        var json = await GetAsync("releases/latest", cancel).ConfigureAwait(false);
        return json == null ? null : Parse(json);
    }

    /// <summary>Recent releases and betas (pre-releases), newest first as GitHub lists them.</summary>
    public async Task<IReadOnlyList<ReleaseInfo>> ReleasesAsync(CancellationToken cancel = default)
    {
        var json = await GetAsync("releases?per_page=30", cancel).ConfigureAwait(false);
        if (json == null) return [];
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray().Select(e => Parse(e, allowPrerelease: true)).OfType<ReleaseInfo>().ToList();
    }

    private static ReleaseInfo? Newest(IEnumerable<ReleaseInfo> releases) =>
        releases.Aggregate((ReleaseInfo?)null, (best, r) => best == null || IsNewer(r.Version, best.Version) ? r : best);

    private async Task<string?> GetAsync(string path, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{ProductInfo.Repository}/{path}");
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue(ProductInfo.Id, "updater"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;   // no release published yet
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}");
        return await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
    }

    internal static ReleaseInfo? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Parse(doc.RootElement, allowPrerelease: false);
    }

    internal static ReleaseInfo? Parse(JsonElement root, bool allowPrerelease)
    {
        if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean()) return null;
        bool prerelease = root.TryGetProperty("prerelease", out var pre) && pre.GetBoolean();
        if (prerelease && !allowPrerelease) return null;
        var tag = root.GetProperty("tag_name").GetString() ?? throw new InvalidDataException("release has no tag");
        var version = tag.TrimStart('v', 'V');
        var page = new Uri(root.GetProperty("html_url").GetString() ?? throw new InvalidDataException("release has no page"));
        var notes = root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "";
        var assets = new List<ReleaseAsset>();
        if (root.TryGetProperty("assets", out var list))
            foreach (var a in list.EnumerateArray())
            {
                var name = a.GetProperty("name").GetString() ?? "";
                var url = a.GetProperty("browser_download_url").GetString();
                if (url == null) continue;
                string? sha = null;
                if (a.TryGetProperty("digest", out var digest) && digest.GetString() is { } d && d.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    sha = d[7..];
                sha ??= HashFromNotes(notes, name);
                assets.Add(new ReleaseAsset(name, new Uri(url), a.TryGetProperty("size", out var size) ? size.GetInt64() : 0, sha?.ToLowerInvariant()));
            }
        return new ReleaseInfo(version, tag, page, notes, assets) { IsPrerelease = prerelease };
    }

    /// <summary>The release notes list "| InterfaceSync-Setup-3.0.1.exe ... | `HASH` |".</summary>
    internal static string? HashFromNotes(string notes, string asset)
    {
        foreach (var line in notes.Split('\n'))
            if (line.Contains(asset, StringComparison.OrdinalIgnoreCase) && Regex.Match(line, @"\b[0-9a-fA-F]{64}\b") is { Success: true } m)
                return m.Value;
        return null;
    }

    /// <summary>"3.0.1" &gt; "3.0.0" &gt; "3.0.0-beta.43" &gt; "3.0.0-dev.42" &gt; "2.9.9". Unparseable versions never count as newer.</summary>
    public static bool IsNewer(string candidate, string current)
    {
        static (Version core, string? pre)? Split(string v)
        {
            var plus = v.IndexOf('+');
            if (plus >= 0) v = v[..plus];
            var dash = v.IndexOf('-');
            var core = dash >= 0 ? v[..dash] : v;
            var pre = dash >= 0 ? v[(dash + 1)..] : null;
            return System.Version.TryParse(core.Count(c => c == '.') == 0 ? core + ".0" : core, out var parsed) ? (Normalize(parsed), pre) : null;
        }
        static Version Normalize(Version v) => new(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0));
        if (Split(candidate) is not { } c || Split(current) is not { } k) return false;
        var byCore = c.core.CompareTo(k.core);
        if (byCore != 0) return byCore > 0;
        if (c.pre == null) return k.pre != null;          // 3.0.0 is newer than 3.0.0-beta.42
        if (k.pre == null) return false;
        return ComparePre(c.pre, k.pre) > 0;
    }

    private static int ComparePre(string a, string b)
    {
        var x = a.Split('.');
        var y = b.Split('.');
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            if (i >= x.Length) return -1;
            if (i >= y.Length) return 1;
            bool nx = int.TryParse(x[i], out var ix), ny = int.TryParse(y[i], out var iy);
            int cmp = nx && ny ? ix.CompareTo(iy) : string.CompareOrdinal(Label(x[i]), Label(y[i]));
            if (cmp != 0) return cmp;
        }
        return 0;
    }

    /// <summary>Betas were called "dev" builds before 3.1, numbered the same way: dev.68 is followed by beta.69.</summary>
    private static string Label(string part) => part.Equals("dev", StringComparison.OrdinalIgnoreCase) ? "beta" : part.ToLowerInvariant();

    /// <summary>
    /// Downloads an asset of the available release into <paramref name="folder"/> and checks its SHA-256.
    /// Returns the file's path; throws if the download isn't from GitHub over https or the hash doesn't match.
    /// </summary>
    public async Task<string> DownloadAsync(ReleaseAsset asset, string folder, CancellationToken cancel = default)
    {
        if (asset.Url.Scheme != Uri.UriSchemeHttps || !IsGitHubHost(asset.Url.Host))
            throw new InvalidDataException($"Refusing to download from {asset.Url.Host}: updates only come from GitHub.");
        if (asset.Sha256 is not { Length: 64 } expected)
            throw new InvalidDataException("The release doesn't publish a SHA-256 for this file, so it can't be checked.");
        Set(UpdateState.Downloading);
        try
        {
            Directory.CreateDirectory(folder);
            var target = Path.Combine(folder, Path.GetFileName(asset.Name));
            var partial = target + ".download";
            using (var request = new HttpRequestMessage(HttpMethod.Get, asset.Url))
            {
                request.Headers.UserAgent.Add(new ProductInfoHeaderValue(ProductInfo.Id, "updater"));
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw new HttpRequestException($"GitHub answered {(int)response.StatusCode} for {asset.Name}");
                if (response.RequestMessage?.RequestUri is { } final && (final.Scheme != Uri.UriSchemeHttps || !IsGitHubHost(final.Host)))
                    throw new InvalidDataException($"The download was redirected to {final.Host}, which isn't GitHub.");
                await using var file = File.Create(partial);
                await response.Content.CopyToAsync(file, cancel).ConfigureAwait(false);
            }
            string actual;
            await using (var read = File.OpenRead(partial))
                actual = Convert.ToHexString(await SHA256.HashDataAsync(read, cancel).ConfigureAwait(false)).ToLowerInvariant();
            if (actual != expected)
            {
                File.Delete(partial);
                throw new InvalidDataException($"{asset.Name} didn't match its published SHA-256, so it was deleted.");
            }
            File.Move(partial, target, overwrite: true);
            _service.Log.Info($"Downloaded {asset.Name} ({asset.Size:N0} bytes, SHA-256 checked).");
            Set(UpdateState.Available);
            return target;
        }
        catch
        {
            Set(UpdateState.Available);
            throw;
        }
    }

    /// <summary>
    /// True when a downloaded installer's product name is this product. Inno Setup pads the name in the installer's
    /// version information with spaces or NULs ("Interface Sync      "), so padding and control characters are ignored.
    /// </summary>
    public static bool IsThisProduct(string? productName) =>
        productName != null &&
        new string(productName.Where(c => !char.IsControl(c)).ToArray()).Trim().Equals(ProductInfo.Name, StringComparison.Ordinal);

    internal static bool IsGitHubHost(string host) =>
        host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);

    private void Set(UpdateState state)
    {
        State = state;
        try { Changed?.Invoke(); } catch (Exception e) { _service.Log.Warn($"Update status refresh failed: {e.Message}"); }
    }
}
