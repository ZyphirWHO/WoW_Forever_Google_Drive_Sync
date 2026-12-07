using System.Net;
using System.Security.Cryptography;
using System.Text;
using InterfaceSync.Core.Logging;
using InterfaceSync.Core.Platform;
using InterfaceSync.Core.Service;
using InterfaceSync.Core.Settings;
using InterfaceSync.Core.Tests.Fakes;
using InterfaceSync.Core.Updates;
using Xunit;

namespace InterfaceSync.Core.Tests;

public sealed class UpdaterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "is-updater", Guid.NewGuid().ToString("N"));
    private readonly FakeClock _clock = new(new DateTime(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc));

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    /// <summary>Answers GitHub's API and downloads from a table of URL → response.</summary>
    private sealed class FakeGitHub : HttpMessageHandler
    {
        public readonly Dictionary<string, Func<HttpResponseMessage>> Routes = new();
        public readonly List<string> Requests = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var url = request.RequestUri!.ToString();
            Requests.Add($"{url} UA={request.Headers.UserAgent}");
            var response = Routes.TryGetValue(url, out var make) ? make() : new HttpResponseMessage(HttpStatusCode.NotFound);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static string Latest => $"https://api.github.com/repos/{ProductInfo.Repository}/releases/latest";

    private static string ReleaseJson(string tag, string assetName, string url, string? digest, bool prerelease = false, string notes = "") =>
        $$"""
        { "tag_name": "{{tag}}", "html_url": "https://github.com/{{ProductInfo.Repository}}/releases/tag/{{tag}}", "draft": false,
          "prerelease": {{(prerelease ? "true" : "false")}}, "body": {{System.Text.Json.JsonSerializer.Serialize(notes)}},
          "assets": [ { "name": "{{assetName}}", "browser_download_url": "{{url}}", "size": 5{{(digest != null ? $", \"digest\": \"sha256:{digest}\"" : "")}} } ] }
        """;

    private (Updater updater, FakeGitHub github, SyncService service) Make(string current = "3.0.0")
    {
        var env = new FakeEnvironment { LocalAppData = Path.Combine(_root, "Local"), UserProfile = Path.Combine(_root, "User"), ProgramData = Path.Combine(_root, "PD") };
        var fs = new PhysicalFileSystem();
        var service = new SyncService(fs, new FakeRegistry(), new FakeProcessList(), env, _clock, new MemoryLog(), new AppPaths(env.LocalAppData), "PC");
        var github = new FakeGitHub();
        return (new Updater(service, new HttpClient(github), _clock, current), github, service);
    }

    [Theory]
    [InlineData("Interface Sync", true)]
    [InlineData("Interface Sync                                        ", true)]     // as Inno Setup writes it
    [InlineData("Interface Sync\0\0\0\0", true)]
    [InlineData("Interface Sync Setup", false)]
    [InlineData("Something Else", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void The_installers_product_name_is_checked_ignoring_padding(string? name, bool ok) =>
        Assert.Equal(ok, Updater.IsThisProduct(name));

    [Theory]
    [InlineData("3.0.1", "3.0.0", true)]
    [InlineData("3.1.0", "3.0.9", true)]
    [InlineData("3.0.0", "3.0.0-dev.42", true)]       // a release beats the dev builds before it
    [InlineData("3.0.0", "3.0.0", false)]
    [InlineData("3.0.0", "3.0.1", false)]
    [InlineData("2.9.9", "3.0.0-dev.1", false)]
    [InlineData("3.0.0-beta.2", "3.0.0-beta.1", true)]
    [InlineData("3.0.0-beta.10", "3.0.0-beta.9", true)]
    [InlineData("3.1.0-beta.69", "3.1.0-dev.68", true)]       // betas were called dev builds: the numbering carries on
    [InlineData("3.1.0-dev.68", "3.1.0-beta.69", false)]
    [InlineData("3.1.0", "3.1.0-beta.69", true)]
    [InlineData("nonsense", "3.0.0", false)]
    public void Versions_compare_like_releases(string candidate, string current, bool newer) =>
        Assert.Equal(newer, Updater.IsNewer(candidate, current));

    [Fact]
    public async Task A_newer_release_is_offered_and_the_check_is_recorded()
    {
        var (updater, github, service) = Make();
        github.Routes[Latest] = () => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(ReleaseJson("v3.0.1", "InterfaceSync-Setup-3.0.1.exe", "https://github.com/x/y/releases/download/v3.0.1/InterfaceSync-Setup-3.0.1.exe", new string('a', 64))) };
        await updater.CheckAsync();
        Assert.Equal(UpdateState.Available, updater.State);
        Assert.Equal("3.0.1", updater.Available!.Version);
        Assert.NotNull(updater.Available.WindowsInstaller);
        Assert.Equal(_clock.UtcNow, service.Settings.LastUpdateCheckUtc);
        Assert.Contains("is available", updater.Describe());
        // Anonymous: only the product's own user agent, nothing about the player or PC.
        Assert.All(github.Requests, r => Assert.EndsWith($"UA={ProductInfo.Id}/updater", r));
    }

    [Fact]
    public async Task No_release_yet_or_the_same_version_means_up_to_date()
    {
        var (updater, github, _) = Make();
        await updater.CheckAsync();                                  // 404: nothing published yet
        Assert.Equal(UpdateState.UpToDate, updater.State);
        Assert.Contains("No release has been published", updater.Describe());   // not "you have the latest"
        Assert.DoesNotContain("latest version", updater.Describe());
        github.Routes[Latest] = () => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(ReleaseJson("v3.0.0", "InterfaceSync-Setup-3.0.0.exe", "https://github.com/x", null)) };
        await updater.CheckAsync();
        Assert.Equal(UpdateState.UpToDate, updater.State);
        Assert.Null(updater.Available);
    }

    private static string Releases => $"https://api.github.com/repos/{ProductInfo.Repository}/releases?per_page=30";

    [Fact]
    public async Task A_test_build_updates_to_the_newest_test_build_or_release()
    {
        var (updater, github, _) = Make("3.0.0-dev.44");
        await updater.CheckAsync();                                  // nothing published at all
        Assert.Equal(UpdateState.UpToDate, updater.State);
        Assert.Contains("betas included (3.0.0-dev.44)", updater.Describe());

        static string Rel(string v, bool pre) => ReleaseJson($"v{v}", $"InterfaceSync-Setup-{v}.exe", $"https://github.com/o/r/releases/download/v{v}/InterfaceSync-Setup-{v}.exe", new string('a', 64), pre);
        github.Routes[Releases] = () => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent($"[{Rel("3.0.0-dev.46", true)}, {Rel("3.0.0-dev.45", true)}, {Rel("2.9.0", false)}]") };
        await updater.CheckAsync();
        Assert.Equal(UpdateState.Available, updater.State);
        Assert.Equal("3.0.0-dev.46", updater.Available!.Version);
        Assert.True(updater.Available.IsPrerelease);
        Assert.NotNull(updater.Available.WindowsInstaller);          // InterfaceSync-Setup-3.0.0-dev.46.exe
        Assert.Contains("Beta 3.0.0-dev.46 is available", updater.Describe());

        // once 3.0.0 is released, it beats every 3.0.0 test build
        github.Routes[Releases] = () => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent($"[{Rel("3.0.0", false)}, {Rel("3.0.0-dev.46", true)}]") };
        await updater.CheckAsync();
        Assert.Equal("3.0.0", updater.Available!.Version);
        Assert.False(updater.Available.IsPrerelease);
    }

    [Fact]
    public async Task Betas_are_offered_only_when_switched_on()
    {
        static string Rel(string v, bool pre) => ReleaseJson($"v{v}", $"InterfaceSync-Setup-{v}.exe", $"https://github.com/o/r/releases/download/v{v}/InterfaceSync-Setup-{v}.exe", new string('a', 64), pre);

        // a published version: off by default, on when chosen
        var (updater, github, service) = Make("3.1.0");
        Assert.False(updater.GetsBetas);
        github.Routes[Releases] = () => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent($"[{Rel("3.1.1-beta.80", true)}, {Rel("3.1.0", false)}]") };
        github.Routes[Latest] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Rel("3.1.0", false)) };
        await updater.CheckAsync();
        Assert.Equal(UpdateState.UpToDate, updater.State);
        service.SavePreference(s => s.BetaUpdates = true);
        await updater.CheckAsync();
        Assert.Equal("3.1.1-beta.80", updater.Available!.Version);

        // a beta: keeps getting betas until switched off, then waits for the next published version
        (updater, github, service) = Make("3.1.0-beta.70");
        Assert.True(updater.GetsBetas);
        github.Routes[Releases] = () => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent($"[{Rel("3.1.0-beta.71", true)}, {Rel("3.0.0", false)}]") };
        github.Routes[Latest] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Rel("3.0.0", false)) };
        await updater.CheckAsync();
        Assert.Equal("3.1.0-beta.71", updater.Available!.Version);
        service.SavePreference(s => s.BetaUpdates = false);
        Assert.False(updater.GetsBetas);
        await updater.CheckAsync();
        Assert.Equal(UpdateState.UpToDate, updater.State);
        github.Routes[Latest] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Rel("3.1.0", false)) };
        await updater.CheckAsync();
        Assert.Equal("3.1.0", updater.Available!.Version);
    }

    [Fact]
    public async Task A_release_build_never_sees_test_builds()
    {
        var (updater, github, _) = Make("3.0.0");
        github.Routes[Releases] = () => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent($"[{ReleaseJson("v3.0.1-dev.50", "x.exe", "https://github.com/x", null, true)}]") };
        await updater.CheckAsync();                                  // asks only for releases/latest (404 here)
        Assert.Equal(UpdateState.UpToDate, updater.State);
        Assert.DoesNotContain(github.Requests, r => r.Contains("per_page"));
    }

    [Fact]
    public async Task Pre_releases_are_not_offered_and_failures_are_reported_plainly()
    {
        var (updater, github, _) = Make();
        github.Routes[Latest] = () => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(ReleaseJson("v3.1.0-beta.1", "x.exe", "https://github.com/x", null, prerelease: true)) };
        await updater.CheckAsync();
        Assert.Equal(UpdateState.UpToDate, updater.State);
        github.Routes[Latest] = () => new HttpResponseMessage(HttpStatusCode.Forbidden) { ReasonPhrase = "rate limit exceeded" };
        await updater.CheckAsync();
        Assert.Equal(UpdateState.Failed, updater.State);
        Assert.Contains("403", updater.Describe());
    }

    [Fact]
    public async Task Automatic_checks_run_at_start_then_every_few_hours_and_not_when_switched_off()
    {
        var (updater, github, service) = Make();
        await updater.CheckIfDueAsync();
        Assert.Single(github.Requests);
        await updater.CheckIfDueAsync();
        Assert.Single(github.Requests);                              // checked minutes ago
        _clock.Advance(TimeSpan.FromHours(3));
        await updater.CheckIfDueAsync();
        Assert.Single(github.Requests);
        _clock.Advance(TimeSpan.FromHours(1));                      // 4 hours: an app left running for days still hears of a release
        await updater.CheckIfDueAsync();
        Assert.Equal(2, github.Requests.Count);
        _clock.Advance(TimeSpan.FromHours(25));
        await updater.CheckIfDueAsync();
        Assert.Equal(3, github.Requests.Count);
        service.SavePreference(s => s.CheckForUpdates = false);
        _clock.Advance(TimeSpan.FromHours(25));
        await updater.CheckIfDueAsync();
        Assert.Equal(3, github.Requests.Count);
    }

    [Fact]
    public async Task A_failed_check_is_tried_again_minutes_later_even_after_a_recent_good_one()
    {
        var (updater, github, service) = Make();
        service.SavePreference(s => s.LastUpdateCheckUtc = _clock.UtcNow.AddHours(-1));   // checked fine an hour ago, before a restart
        github.Routes[Latest] = () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);   // no network yet at sign-in
        await updater.CheckIfDueAsync();
        Assert.Equal(UpdateState.Failed, updater.State);
        Assert.Single(github.Requests);
        _clock.Advance(TimeSpan.FromMinutes(5));
        await updater.CheckIfDueAsync();
        Assert.Single(github.Requests);                              // not every poll
        _clock.Advance(Updater.RetryAfterFailure);
        github.Routes[Latest] = () => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(ReleaseJson("v3.0.1", "InterfaceSync-Setup-3.0.1.exe", "https://github.com/x/y/releases/download/v3.0.1/InterfaceSync-Setup-3.0.1.exe", new string('a', 64))) };
        await updater.CheckIfDueAsync();
        Assert.Equal(2, github.Requests.Count);
        Assert.Equal(UpdateState.Available, updater.State);
    }

    private static string Rel(string v, bool pre) => ReleaseJson($"v{v}", $"InterfaceSync-Setup-{v}.exe", $"https://github.com/o/r/releases/download/v{v}/InterfaceSync-Setup-{v}.exe", new string('a', 64), pre);

    private static void Publish(FakeGitHub github, params (string version, bool beta)[] releases) =>
        github.Routes[Releases] = () => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent("[" + string.Join(",", releases.Select(r => Rel(r.version, r.beta))) + "]") };

    [Fact]
    public async Task A_new_release_is_announced_once_then_again_only_after_a_few_days()
    {
        var (updater, github, service) = Make("3.1.0");
        service.SavePreference(s => s.BetaUpdates = true);
        Publish(github, ("3.1.1", false));
        await updater.CheckAsync();
        Assert.True(updater.ShouldRemind());
        updater.Reminded();
        Assert.False(updater.ShouldRemind());                        // not on every check or restart
        _clock.Advance(TimeSpan.FromDays(1));
        await updater.CheckAsync();
        Assert.False(updater.ShouldRemind());
        _clock.Advance(Updater.RemindAgainAfter);
        Assert.True(updater.ShouldRemind());                         // still not installed: a gentle second reminder
        updater.Reminded();
        Publish(github, ("3.1.2", false));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await updater.CheckAsync();
        Assert.True(updater.ShouldRemind());                         // a newer release: at once
    }

    [Fact]
    public async Task Betas_are_announced_at_most_once_a_day()
    {
        var (updater, github, _) = Make("3.1.0-beta.70");
        Publish(github, ("3.1.0-beta.71", true));
        await updater.CheckAsync();
        Assert.True(updater.ShouldRemind());
        updater.Reminded();
        Publish(github, ("3.1.0-beta.72", true));
        _clock.Advance(TimeSpan.FromHours(5));
        await updater.CheckAsync();
        Assert.Equal("3.1.0-beta.72", updater.Available!.Version);
        Assert.True(updater.Offers);                                 // still shown in the tray menu and window
        Assert.False(updater.ShouldRemind());                        // but no second pop-up the same day
        _clock.Advance(TimeSpan.FromHours(20));
        Assert.True(updater.ShouldRemind());
    }

    [Fact]
    public async Task A_skipped_version_is_not_offered_but_a_newer_one_is()
    {
        var (updater, github, service) = Make("3.1.0");
        service.SavePreference(s => s.BetaUpdates = true);
        Publish(github, ("3.1.1", false));
        await updater.CheckAsync();
        int changes = 0;
        updater.Changed += () => changes++;
        updater.Skip();
        Assert.Equal(1, changes);
        Assert.Equal("3.1.1", service.Settings.SkippedVersion);
        Assert.True(updater.IsSkipped);
        Assert.False(updater.Offers);
        Assert.False(updater.ShouldRemind());
        Assert.Equal(UpdateState.Available, updater.State);          // Settings → Updates can still install it

        _clock.Advance(TimeSpan.FromDays(10));
        await updater.CheckAsync();
        Assert.False(updater.ShouldRemind());                        // skipped stays skipped

        Publish(github, ("3.1.2", false));
        await updater.CheckAsync();
        Assert.False(updater.IsSkipped);
        Assert.True(updater.Offers);
        Assert.True(updater.ShouldRemind());

        updater.Skip();
        updater.Skip(false);
        Assert.Null(service.Settings.SkippedVersion);
        Assert.True(updater.Offers);
    }

    [Fact]
    public async Task A_download_is_kept_only_when_its_SHA256_matches()
    {
        var bytes = Encoding.UTF8.GetBytes("installer bytes");
        var good = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        const string url = "https://github.com/o/r/releases/download/v3.0.1/InterfaceSync-Setup-3.0.1.exe";
        var (updater, github, _) = Make();
        github.Routes[url] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        var folder = Path.Combine(_root, "Updates");

        var path = await updater.DownloadAsync(new ReleaseAsset("InterfaceSync-Setup-3.0.1.exe", new Uri(url), bytes.Length, good), folder);
        Assert.Equal(bytes, File.ReadAllBytes(path));

        var bad = await Assert.ThrowsAsync<InvalidDataException>(() =>
            updater.DownloadAsync(new ReleaseAsset("InterfaceSync-Setup-3.0.1.exe", new Uri(url), bytes.Length, new string('0', 64)), Path.Combine(_root, "Other")));
        Assert.Contains("didn't match", bad.Message);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "Other")));   // nothing left behind
    }

    [Fact]
    public async Task Downloads_must_come_from_GitHub_over_https_with_a_published_hash()
    {
        var (updater, _, _) = Make();
        await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAsync(new ReleaseAsset("a.exe", new Uri("https://example.com/a.exe"), 1, new string('a', 64)), _root));
        await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAsync(new ReleaseAsset("a.exe", new Uri("http://github.com/a.exe"), 1, new string('a', 64)), _root));
        await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAsync(new ReleaseAsset("a.exe", new Uri("https://github.com/a.exe"), 1, null), _root));
    }

    [Fact]
    public void Without_GitHubs_digest_the_hash_comes_from_the_release_notes_table()
    {
        var hash = new string('b', 64);
        var json = ReleaseJson("v3.0.1", "InterfaceSync-Setup-3.0.1.exe", "https://github.com/x", null,
            notes: $"| File | SHA-256 |\n|---|---|\n| InterfaceSync-Setup-3.0.1.exe (installer, recommended) | `{hash.ToUpperInvariant()}` |\n");
        var release = Updater.Parse(json)!;
        Assert.Equal(hash, release.WindowsInstaller!.Sha256);
    }
}
