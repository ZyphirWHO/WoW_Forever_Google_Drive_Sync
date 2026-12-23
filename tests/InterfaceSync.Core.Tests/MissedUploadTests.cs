using InterfaceSync.Core.Platform;
using InterfaceSync.Core.Sync;
using InterfaceSync.Core.Tests.Fakes;
using Xunit;

namespace InterfaceSync.Core.Tests;

/// <summary>
/// 2026-12-22: the laptop played and uploaded while its Google Drive hadn't downloaded what the PC uploaded that
/// morning. Its list named its own older files, Drive kept the PC's newer ones, and the PC waited forever for
/// versions that were never uploaded.
/// </summary>
public sealed class MissedUploadTests : IDisposable
{
    private const string Shared = @"PLAYER#1\SavedVariables\Shared.lua", PcOnly = @"PLAYER#1\SavedVariables\PcPlayed.lua";
    private readonly SimWorld _world = new();
    public void Dispose() => _world.Dispose();

    private string CloudRoot => Path.GetDirectoryName(_world.CloudAccount())!;
    private string InCloud(string relative) => Path.Combine(_world.CloudAccount(), relative.Replace('\\', Path.DirectorySeparatorChar));
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(15), Minutes5 = TimeSpan.FromMinutes(5);

    private static void Mirror(string from, string to)
    {
        if (Directory.Exists(to)) Directory.Delete(to, true);
        foreach (var f in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, f));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(f, target, true);
            File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(f));
        }
    }

    private CommitFile Commit() => CommitFile.TryRead(new PhysicalFileSystem(), _world.CommitFilePath())!;

    /// <summary>Leaves the shared cloud as the PC sees it after the laptop's upload; <paramref name="mixed"/>: as Drive merged it.</summary>
    private (SimulatedPc pc, SimulatedPc laptop) LaptopUploadsWithoutThePcs(bool history, bool mixed = true)
    {
        var pc = _world.Pc("PC");
        pc.WriteSetting(Shared, "shared 1");
        pc.WriteSetting(PcOnly, "old");
        Assert.Equal(SyncOutcome.Pushed, pc.Sync.Tick());
        _world.Clock.Advance(Minutes5);
        var laptop = _world.Pc("Laptop");
        Assert.Equal(SyncOutcome.Pulled, laptop.Sync.Tick());

        string stale = Path.Combine(_world.Root, "stale"), pcs = Path.Combine(_world.Root, "pcs");
        Mirror(CloudRoot, stale);
        _world.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(SyncOutcome.Pushed, pc.PlaySession((PcOnly, "much newer on the PC")));
        Mirror(CloudRoot, pcs);

        Mirror(stale, CloudRoot);                                       // the laptop's Drive hasn't caught up
        _world.Clock.Advance(TimeSpan.FromHours(8));
        Assert.Equal(SyncOutcome.Pushed, laptop.PlaySession((Shared, "changed on the laptop")));
        if (!history)
        {
            var c = Commit();
            c.Ancestors = null;
            c.Write(new PhysicalFileSystem(), _world.CommitFilePath());
        }
        if (mixed)
        {
            File.Copy(Path.Combine(pcs, "WTF-Account", "PLAYER#1", "SavedVariables", "PcPlayed.lua"), InCloud(PcOnly), true);
            File.SetLastWriteTimeUtc(InCloud(PcOnly), File.GetLastWriteTimeUtc(Path.Combine(pcs, "WTF-Account", "PLAYER#1", "SavedVariables", "PcPlayed.lua")));
        }
        return (pc, laptop);
    }

    [Theory]
    [InlineData(false)]     // uploaded by beta.81 or earlier, as it really happened
    [InlineData(true)]
    public void Files_that_will_never_arrive_end_in_a_question_not_an_endless_wait(bool history)
    {
        var (pc, laptop) = LaptopUploadsWithoutThePcs(history);

        Assert.Equal(SyncOutcome.Waiting, pc.PollAfter(Poll));          // they might still be on their way
        Assert.Equal(SyncOutcome.Waiting, pc.PollAfter(TimeSpan.FromMinutes(4)));
        Assert.Equal(SyncOutcome.Conflict, pc.PollAfter(TimeSpan.FromMinutes(1)));
        Assert.True(pc.Sync.State.Conflict is { MissedOurs: true, Mixed: true, Suggested: KeepChoice.Local, CloudPushedBy: "Laptop" });
        Assert.Equal("much newer on the PC", pc.ReadSetting(PcOnly));

        // Keeping the PC's repairs the cloud, and the laptop gets them without a question.
        Assert.Equal(SyncOutcome.Pushed, pc.Sync.ResolveConflict(KeepChoice.Local));
        Assert.Equal("shared 1", File.ReadAllText(InCloud(Shared)));
        Assert.Contains(pc.Backups.List("_retail_"), b => File.Exists(Path.Combine(b.Path, "PLAYER#1", "SavedVariables", "Shared.lua"))
            && File.ReadAllText(Path.Combine(b.Path, "PLAYER#1", "SavedVariables", "Shared.lua")) == "changed on the laptop");
        var asked = laptop.PollAfter(Minutes5);
        Assert.Equal(SyncOutcome.Pulled, asked);
        Assert.Equal("much newer on the PC", laptop.ReadSetting(PcOnly));
        Assert.Equal(SyncOutcome.NothingToDo, pc.PollAfter(Minutes5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Taking_the_other_computers_changes_keeps_the_rest_and_repairs_the_cloud(bool history)
    {
        var (pc, laptop) = LaptopUploadsWithoutThePcs(history);
        pc.PollAfter(Poll);
        Assert.Equal(SyncOutcome.Conflict, pc.PollAfter(Minutes5));

        Assert.Equal(SyncOutcome.Pushed, pc.Sync.ResolveConflict(KeepChoice.Cloud));
        Assert.Null(pc.Sync.State.Conflict);
        Assert.Equal("changed on the laptop", pc.ReadSetting(Shared));
        Assert.Equal("much newer on the PC", pc.ReadSetting(PcOnly));
        Assert.Equal(SyncOutcome.NothingToDo, pc.PollAfter(Minutes5));
        Assert.Equal(SyncOutcome.Pulled, laptop.PollAfter(Minutes5));
        Assert.Equal("much newer on the PC", laptop.ReadSetting(PcOnly));
        Assert.Equal("changed on the laptop", laptop.ReadSetting(Shared));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_complete_upload_made_without_this_computers_settings_is_not_taken_silently(bool history)
    {
        var (pc, _) = LaptopUploadsWithoutThePcs(history, mixed: false);
        Assert.Equal(SyncOutcome.Conflict, pc.PollAfter(Poll));
        Assert.True(pc.Sync.State.Conflict is { MissedOurs: true, Mixed: false });
        Assert.Equal("much newer on the PC", pc.ReadSetting(PcOnly));
        Assert.Equal(SyncOutcome.Pulled, pc.Sync.ResolveConflict(KeepChoice.Cloud));
        Assert.Equal("changed on the laptop", pc.ReadSetting(Shared));
    }

    [Fact]
    public void Playing_on_the_stuck_computer_still_ends_in_the_question()
    {
        var (pc, _) = LaptopUploadsWithoutThePcs(history: false);
        pc.PlaySession((Shared, "PC played again"));
        Assert.Equal(SyncOutcome.Conflict, pc.PollAfter(Minutes5));
        Assert.Equal("PC played again", pc.ReadSetting(Shared));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_slow_download_of_an_upload_that_did_have_our_settings_just_waits(bool history)
    {
        var pc = _world.Pc("PC");
        pc.WriteSetting(Shared, "shared 1");
        pc.Sync.Tick();
        _world.Clock.Advance(Minutes5);
        var laptop = _world.Pc("Laptop");
        laptop.Sync.Tick();
        // Several uploads while the PC was off: its own is further back in the history.
        laptop.PlaySession((Shared, "second"));
        laptop.PlaySession((Shared, "third, longer"));
        if (!history) { var c = Commit(); c.Ancestors = null; c.Write(new PhysicalFileSystem(), _world.CommitFilePath()); }
        var arrived = File.ReadAllBytes(InCloud(Shared));
        var stamp = File.GetLastWriteTimeUtc(InCloud(Shared));
        File.Copy(Path.Combine(pc.AccountPath, "PLAYER#1", "SavedVariables", "Shared.lua"), InCloud(Shared), true);
        File.SetLastWriteTimeUtc(InCloud(Shared), File.GetLastWriteTimeUtc(Path.Combine(pc.AccountPath, "PLAYER#1", "SavedVariables", "Shared.lua")));

        for (int i = 0; i < 4; i++) Assert.Equal(SyncOutcome.Waiting, pc.PollAfter(Minutes5));
        File.WriteAllBytes(InCloud(Shared), arrived);
        File.SetLastWriteTimeUtc(InCloud(Shared), stamp);
        Assert.Equal(SyncOutcome.Pulled, pc.PollAfter(Poll));
        Assert.Equal("third, longer", pc.ReadSetting(Shared));
    }

    [Fact]
    public void Restoring_an_old_backup_on_one_computer_is_not_mistaken_for_a_missed_upload()
    {
        var pc = _world.Pc("PC");
        pc.WriteSetting(Shared, "good");
        pc.Sync.Tick();
        _world.Clock.Advance(Minutes5);
        var laptop = _world.Pc("Laptop");
        laptop.Sync.Tick();
        laptop.PlaySession((Shared, "broken by an addon"));
        pc.PollAfter(Minutes5);
        laptop.PlaySession((Shared, "still broken"));
        Assert.Equal(SyncOutcome.Pulled, pc.PollAfter(Minutes5));
        var good = laptop.Backups.List("_retail_").First(b => File.ReadAllText(Path.Combine(b.Path, "PLAYER#1", "SavedVariables", "Shared.lua")) == "broken by an addon");
        Assert.Equal(SyncOutcome.Pushed, laptop.Sync.RestoreBackup(good));
        Assert.Equal(SyncOutcome.Pulled, pc.PollAfter(Minutes5));
        Assert.Equal("broken by an addon", pc.ReadSetting(Shared));
    }

    [Fact]
    public void A_file_Drive_holds_twice_is_read_from_the_copy_that_matches()
    {
        var pc = _world.Pc("PC");
        pc.WriteSetting(Shared, "shared 1");
        pc.Sync.Tick();
        _world.Clock.Advance(Minutes5);
        var laptop = _world.Pc("Laptop");
        laptop.Sync.Tick();
        laptop.PlaySession((Shared, "from the laptop"));
        // On this computer Drive gives the plain name to the other, older file.
        File.Move(InCloud(Shared), InCloud(@"PLAYER#1\SavedVariables\Shared (1).lua"));
        File.WriteAllText(InCloud(Shared), "an older duplicate");

        Assert.Equal(SyncOutcome.Pulled, pc.PollAfter(Minutes5));
        Assert.Equal("from the laptop", pc.ReadSetting(Shared));
        Assert.Null(pc.ReadSetting(@"PLAYER#1\SavedVariables\Shared (1).lua"));
    }

    /// <summary>
    /// 2026-12-23: Drive held Gargul's .lua.bak twice. The PC took the second for a file of its own and listed it; the
    /// laptop then waited for it forever, whichever of the two its Drive showed as "(1)".
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_listed_duplicate_of_a_lua_bak_file_is_not_waited_for(bool swapped)
    {
        const string Bak = Shared + ".bak", Copy = @"PLAYER#1\SavedVariables\Shared (1).lua.bak";
        var pc = _world.Pc("PC");
        pc.WriteSetting(Shared, "1");
        pc.WriteSetting(Bak, "0");
        pc.Sync.Tick();
        _world.Clock.Advance(Minutes5);
        var laptop = _world.Pc("Laptop");
        Assert.Equal(SyncOutcome.Pulled, laptop.Sync.Tick());
        _world.Clock.Advance(Minutes5);
        Assert.Equal(SyncOutcome.Pushed, pc.PlaySession((Shared, "from the PC"), (Bak, "newer backup")));

        var older = _world.Clock.UtcNow - TimeSpan.FromHours(8);
        File.WriteAllText(InCloud(Copy), "the duplicate, older");
        File.SetLastWriteTimeUtc(InCloud(Copy), older);
        var commit = Commit();
        commit.Files.Add(new ManifestEntry(Copy, new FileInfo(InCloud(Copy)).Length, older));
        commit.Write(new PhysicalFileSystem(), _world.CommitFilePath());
        if (swapped)
        {
            File.Move(InCloud(Bak), InCloud("x"));
            File.Move(InCloud(Copy), InCloud(Bak));
            File.Move(InCloud("x"), InCloud(Copy));
        }
        else File.Delete(InCloud(Copy));

        Assert.Equal(SyncOutcome.Pulled, laptop.PollAfter(Minutes5));
        Assert.Equal("from the PC", laptop.ReadSetting(Shared));
        Assert.Equal("newer backup", laptop.ReadSetting(Bak));
        Assert.Null(laptop.ReadSetting(Copy));
        Assert.Equal(SyncOutcome.NothingToDo, laptop.PollAfter(Minutes5));
        Assert.Equal(SyncOutcome.NothingToDo, pc.PollAfter(Minutes5));

        Assert.Equal(SyncOutcome.Pushed, laptop.PlaySession((Shared, "laptop again"), (Bak, "from the PC")));
        Assert.DoesNotContain(Commit().Files, f => f.RelativePath == Copy);
        Assert.Equal(SyncOutcome.Pulled, pc.PollAfter(Minutes5));
        Assert.Equal("laptop again", pc.ReadSetting(Shared));
        Assert.Equal("from the PC", pc.ReadSetting(Bak));
    }

    [Fact]
    public void A_duplicate_of_the_same_size_is_told_apart_by_its_time()
    {
        var pc = _world.Pc("PC");
        pc.WriteSetting(Shared, "AAA");
        pc.Sync.Tick();
        _world.Clock.Advance(Minutes5);
        var laptop = _world.Pc("Laptop");
        laptop.Sync.Tick();
        _world.Clock.Advance(Minutes5);
        pc.PlaySession((Shared, "BBB"));
        File.Move(InCloud(Shared), InCloud(@"PLAYER#1\SavedVariables\Shared (1).lua"));
        File.WriteAllText(InCloud(Shared), "AAA");
        File.SetLastWriteTimeUtc(InCloud(Shared), _world.Clock.UtcNow - TimeSpan.FromHours(8));

        Assert.Equal(SyncOutcome.Pulled, laptop.PollAfter(Minutes5));
        Assert.Equal("BBB", laptop.ReadSetting(Shared));
    }

    [Fact]
    public void After_waking_an_upload_first_gives_the_cloud_app_time_but_not_when_shutting_down()
    {
        var pc = _world.Pc("PC");
        pc.Timing = new SyncTiming();
        pc.Restart();
        pc.WriteSetting(Shared, "1");
        Assert.Equal(SyncOutcome.Pushed, pc.Sync.Tick());

        _world.Clock.Advance(TimeSpan.FromHours(8));                    // asleep; an edit is found on waking
        pc.WriteSetting(Shared, "2");
        Assert.Equal(SyncOutcome.Waiting, pc.Sync.Tick());
        Assert.Equal("Checking for newer settings before uploading", pc.Sync.StatusText);
        Assert.Equal("1", File.ReadAllText(InCloud(Shared)));
        Assert.Equal(SyncOutcome.Waiting, pc.PollAfter(TimeSpan.FromMinutes(2)));
        Assert.Equal(SyncOutcome.Pushed, pc.PollAfter(TimeSpan.FromMinutes(1)));

        _world.Clock.Advance(TimeSpan.FromHours(8));
        pc.GameRunning = true;
        pc.Sync.Tick();
        pc.WriteSetting(Shared, "33");
        pc.GameRunning = false;
        Assert.True(pc.Sync.FinishUpload(TimeSpan.Zero));
        Assert.Equal("33", File.ReadAllText(InCloud(Shared)));
    }
}
