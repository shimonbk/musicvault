using System.Security.Cryptography;
using System.Text;

namespace MusicVault.Tests;

public partial class MatchingTests
{
    [Fact]
    public void RecoveryMoveOnlyLeavesFilenameDiscrepancy()
    {
        var plan = PrepareRecovery(RecoveryAction.Move);
        Assert.Equal("other.mp3", Path.GetFileName(plan.Items.Single().Target));
        Assert.Equal("Completed", Recovery.Apply(plan.Id, allowMove: true).State);
        Assert.Equal(0, Recovery.Refresh(new(), default).Verified);
        Assert.Equal("Renamed", matches.Page().Single().Status);
    }

    [Fact]
    public void RecoveryQuickScanCannotRelocateARequiredTrack()
    {
        Import();
        var path = Write("Music/Elsewhere/wrong.mp3");
        Scan(collection, ScanMode.Quick);
        matches.Run(new());
        Recovery.Configure(new(Extras: Directory.CreateDirectory(Path.Combine(temp, "Extras")).FullName));
        var id = matches.Page(MatchFilter.Extras).Single().Id;
        Assert.Throws<IOException>(() => Recovery.Preview([id], RecoveryAction.Quarantine));
        Assert.Equal(Sample, File.ReadAllText(path));
    }

    [Fact]
    public void RecoveryRefusesOutsidePathsAndInsufficientSpace()
    {
        var plan = PrepareRecovery();
        var i = plan.Items.Single();
        using var pins = new PathPins();
        Assert.Throws<InvalidDataException>(() => pins.Validate(i.To, i.Source));
        Assert.Throws<InvalidDataException>(() => pins.Validate(i.To, i.Target + ":stream"));
        Assert.Throws<IOException>(() => ProtectedFiles.Space(i.To.Path, long.MaxValue));
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public void RecoveryNeverMovesSharedCandidate()
    {
        Import("track.mp3,9,CBF43926,Album\nother.mp3,9,CBF43926,More");
        var path = Write("Music/Elsewhere/wrong.mp3");
        Scan(collection);
        matches.Run(new());
        long id = matches.Page().First().Id;
        Assert.Throws<IOException>(() => Recovery.Preview([id], RecoveryAction.MoveRename));
        var plan = Recovery.Preview(matches.Page().Select(x => x.Id), RecoveryAction.Copy);
        Assert.Equal(2, plan.Items.Count);
        Assert.Equal("Completed", Recovery.Apply(plan.Id).State);
        Assert.Equal(Sample, File.ReadAllText(path));
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecoveryCopyFirstRetainsOriginalOnlyAfterVerifiedPublish(bool changeSource)
    {
        var plan = PrepareRecovery(RecoveryAction.MoveRename);
        // Exercise the cross-volume protocol with a forced copy on the disposable volume.
        var item = plan.Items.Single() with
        {
            CopyFirst = true
        };
        List<string> log = [];
        var batch = new RecoveryBatch([item], (_, step, _) =>
        {
            log.Add(step);
            if (step == "DestinationVerified" && changeSource)
                File.WriteAllText(item.Source, "new owner");
        });
        var outcome = batch.Apply(default);
        Assert.Equal(changeSource ? "CopiedNotMoved" : "Completed", outcome.State);
        Assert.Equal(Sample, File.ReadAllText(item.Target));
        Assert.True(log.IndexOf("SourceRetained intent") > log.IndexOf("DestinationVerified"));
        Assert.Equal(changeSource, File.Exists(item.Source));
        Assert.Equal(!changeSource, File.Exists(item.Park));
        if (changeSource)
            Assert.Equal("new owner", File.ReadAllText(item.Source));
        else
            ProtectedFiles.Check(item.Original, ProtectedFiles.Inspect(item.Park));
    }

    static string Digest(string data) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(data)));
    [Fact]
    public void RecoveryAutoRequiresExplicitScopeAndStrongUniqueEvidence()
    {
        Import($"track.mp3,9,{Digest(Sample)},Album", "name,bytes,SHA256,dir\n");
        Write("Fills/fill.mp3");
        Scan(collection);
        Scan(fills);
        matches.Run(new());
        Assert.Null(Recovery.Automatic(default));
        Recovery.Configure(new(Path.Combine(temp, "Fills"), Path.Combine(temp, "Music")));
        Assert.Equal("Completed", Recovery.Automatic(default)?.State);
        Assert.Equal(Sample, File.ReadAllText(Target));
        Assert.Equal(1, Recovery.Refresh(new(), default).Verified);
        Assert.Null(Recovery.Automatic(default));
        Assert.Throws<IOException>(() => Recovery.Preview([matches.Page().Single().Id], RecoveryAction.MoveRename));
    }
    [Fact]
    public void RecoveryAutoRejectsWeakAndChangedCatalog()
    {
        var plan = PrepareRecovery();
        Recovery.Configure(new(Path.Combine(temp, "Fills"), Path.Combine(temp, "Music")));
        Assert.Throws<IOException>(() => Recovery.Automatic(default));
        File.AppendAllText(Path.Combine(temp, "Lists", "main.csv"), "\n");
        Assert.Throws<IOException>(() => Recovery.Apply(plan.Id));
        Assert.False(File.Exists(Target));
    }
    [Fact]
    public void RecoveryQuarantineAndFolderCleanupNeverRemoveNewContents()
    {
        Import();
        var original = Write("Music/Live/unlisted.mp3", "extra");
        Scan(collection);
        matches.Run(new());
        var extra = Directory.CreateDirectory(Path.Combine(temp, "Extra")).FullName;
        Recovery.Configure(new(Extras: extra));
        var plan = Recovery.Preview([matches.Page(MatchFilter.Extras).Single().Id], RecoveryAction.Quarantine);
        Assert.Equal("Completed", Recovery.Apply(plan.Id, allowMove: true).State);
        Assert.Equal("extra", File.ReadAllText(Path.Combine(extra, "Live", "unlisted.mp3")));
        var folder = Assert.Single(Recovery.EmptyFolders(default));
        Write("Music/Live/new.mp3");
        Assert.Throws<IOException>(() => Recovery.RemoveEmpty(folder));
        Assert.Equal("Undone", Recovery.Undo(plan.Id).State);
        Assert.Equal("extra", File.ReadAllText(original));
        var empty = Directory.CreateDirectory(Path.Combine(temp, "Music", "empty")).FullName;
        Recovery.RemoveEmpty(Assert.Single(Recovery.EmptyFolders(default)));
        Assert.False(Directory.Exists(empty));
    }
    [Fact]
    public void RecoverySwapsTwoNamesAndRestoresBoth()
    {
        Import($"A.mp3,9,{Digest(Sample)},Album\nB.mp3,9,{Digest("987654321")},Album", "name,bytes,SHA256,dir\n");
        var a = Write("Music/Album/A.mp3", "987654321");
        var b = Write("Music/Album/B.mp3");
        Scan(collection);
        matches.Run(new());
        var ids = matches.Page().Select(x => x.Id).ToArray();
        Assert.Throws<IOException>(() => Recovery.Preview([ids[0]], RecoveryAction.Rename));
        var p = Recovery.Preview(ids, RecoveryAction.Rename);
        var result = Recovery.Apply(p.Id, true, true);
        Assert.True(result.State == "Completed", result.Detail);
        Assert.Equal(Sample, File.ReadAllText(a));
        Assert.Equal("987654321", File.ReadAllText(b));
        Assert.Equal("Undone", Recovery.Undo(p.Id).State);
        Assert.Equal(Sample, File.ReadAllText(b));
        Assert.Equal("987654321", File.ReadAllText(a));
    }
    [Fact]
    public void RecoveryNeverReplaysInterruptedJournal()
    {
        var p = PrepareRecovery(replace: true);
        var i = p.Items.Single();
        Assert.Equal("Completed", Recovery.Apply(p.Id, true).State);
        Sql("UPDATE recovery_batches SET state='Running'");
        vault.ReconcileRecovery();
        var history = Assert.Single(Recovery.History());
        Assert.Equal("NeedsReconciliation", history.State);
        Assert.Contains(i.Original.Sha256, history.Detail);
        Assert.Contains(i.Occupant!.Sha256, history.Detail);
        Assert.Throws<IOException>(() => Recovery.Apply(p.Id, true));
        Assert.Equal(Sample, File.ReadAllText(Target));
        Assert.Equal("wrong", File.ReadAllText(i.Backup));
    }
    [Fact]
    public void RecoveryBackupRestoreUndoAndScanExclusion()
    {
        var p = PrepareRecovery(replace: true);
        var i = p.Items.Single();
        Assert.Equal("Completed", Recovery.Apply(p.Id, true).State);
        Assert.Equal(0, Recovery.Refresh(new(), default).Extras);
        Assert.Equal("Undone", Recovery.Undo(p.Id).State);
        ProtectedFiles.Check(i.Occupant!, ProtectedFiles.Inspect(Target));
        Assert.Equal(Sample, File.ReadAllText(i.Stage));
        Assert.Equal(0, Recovery.Refresh(new(), default).Extras);
    }
    [Fact]
    public void RecoveryBlockedByLockedSourceOrCancellation()
    {
        var p = PrepareRecovery();
        using (var locked = File.Open(p.Items.Single().Source, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal("Failed", Recovery.Apply(p.Id).State);
        Assert.False(File.Exists(Target));
        Recovery.Refresh(new(), default);
        var retry = Recovery.Preview([matches.Page().Single().Id], RecoveryAction.Copy);
        using var stop = new CancellationTokenSource();
        var result = Recovery.Apply(retry.Id, token: stop.Token, observe: step => { if (step == "StagedVerified") stop.Cancel(); });
        Assert.Equal("Cancelled", result.State);
        Assert.False(File.Exists(Target));
    }
}
