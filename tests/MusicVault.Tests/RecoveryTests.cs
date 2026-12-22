namespace MusicVault.Tests;

public partial class MatchingTests
{
    Vault.RecoveryService Recovery => matches.Recovery;
    string Target => Path.Combine(temp, @"Music\Album\track.mp3");
    RecoveryPreview PrepareRecovery(RecoveryAction action = RecoveryAction.Copy, string source = "Fills/other.mp3", bool replace = false)
    {
        Import();
        Write(source);
        if (replace)
            Write("Music/Album/track.mp3", "wrong");
        Scan(collection);
        Scan(fills);
        matches.Run(new());
        return Recovery.Preview([Assert.Single(matches.Page()).Id], action);
    }

    [Theory]
    [InlineData(RecoveryAction.Copy, "Fills/other.mp3")]
    [InlineData(RecoveryAction.HardLink, "Fills/other.mp3")]
    [InlineData(RecoveryAction.Rename, "Music/Album/TRACK.mp3")]
    [InlineData(RecoveryAction.Rename, "Music/Album/other.mp3")]
    [InlineData(RecoveryAction.Move, "Music/Old/track.mp3")]
    [InlineData(RecoveryAction.MoveRename, "Music/Old/other.mp3")]
    public void RecoveryPreservesBytesMetadataAndUndoes(RecoveryAction action, string source)
    {
        var plan = PrepareRecovery(action, source);
        var i = Assert.Single(plan.Items);
        Assert.False(Directory.Exists(Path.GetDirectoryName(i.Stage)));
        if (action != RecoveryAction.Copy)
            Assert.Throws<IOException>(() => Recovery.Apply(plan.Id));
        var result = Recovery.Apply(plan.Id, allowMove: true, allowLink: true);
        Assert.True(result.State == "Completed", result.Detail);
        var final = ProtectedFiles.Inspect(Target);
        Assert.Equal(i.Original.Stamp.Created, final.Stamp.Created);
        Assert.Equal(i.Original.Stamp.Modified, final.Stamp.Modified);
        Assert.Equal(i.Original.Sha256, final.Sha256);
        if (action != RecoveryAction.Copy)
            Assert.Equal(i.Original.Stamp, final.Stamp);
        if (!i.Moves)
            ProtectedFiles.Check(i.Original, ProtectedFiles.Inspect(i.Source));
        Assert.Contains(Target, Directory.GetFiles(Path.GetDirectoryName(Target)!));
        Assert.Equal(1, Recovery.Refresh(new(), default).Verified);
        Assert.Equal("Undone", Recovery.Undo(plan.Id).State);
        ProtectedFiles.Check(i.Original, ProtectedFiles.Inspect(i.Source));
        Assert.Throws<IOException>(() => Recovery.Undo(plan.Id));
    }
    [Fact]
    public void RecoveryRequiresReplacementConsentAndRefusesStaleUndo()
    {
        var plan = PrepareRecovery(replace: true);
        var item = plan.Items.Single();
        Assert.Throws<IOException>(() => Recovery.Apply(plan.Id));
        Assert.Equal("wrong", File.ReadAllText(Target));
        var result = Recovery.Apply(plan.Id, true);
        Assert.True(result.State == "Completed", result.Detail);
        Assert.Equal("wrong", File.ReadAllText(item.Backup));
        File.WriteAllText(Target, "new owner");
        Assert.Throws<IOException>(() => Recovery.Undo(plan.Id));
        Assert.Equal("new owner", File.ReadAllText(Target));
        Assert.Equal("wrong", File.ReadAllText(item.Backup));
    }
    [Theory]
    [InlineData("Stage intent")]
    [InlineData("Staged")]
    [InlineData("StagedVerified")]
    [InlineData("BackupCommitted intent")]
    [InlineData("BackupCommitted")]
    [InlineData("DestinationCommitted intent")]
    [InlineData("DestinationCommitted")]
    [InlineData("DestinationVerified")]
    public void RecoveryFailureInjection(string point)
    {
        var plan = PrepareRecovery(replace: true);
        var result = Recovery.Apply(plan.Id, true, observe: step =>
        {
            if (step == point)
            {
                // Simulate restart from the actual committed database at this transition.
                var snapshot = new Vault(vault.Backup());
                Assert.Equal(1, snapshot.ReconcileRecovery());
                var interrupted = Assert.Single(snapshot.Matches(profile).Recovery.History());
                Assert.Equal("NeedsReconciliation", interrupted.State);
                Assert.Contains(plan.Items.Single().Original.Sha256, interrupted.Detail);
                Assert.Equal(0, snapshot.ReconcileRecovery());
                throw new IOException("Injected failure");
            }
        });
        Assert.Equal("Failed", result.State);
        Assert.Equal("Injected failure", result.Detail);
        ProtectedFiles.Check(plan.Items.Single().Occupant!, ProtectedFiles.Inspect(Target));
    }
    [Fact]
    public void RecoveryRaceCannotOverwriteCompetitor()
    {
        var plan = PrepareRecovery(replace: true);
        var result = Recovery.Apply(plan.Id, true, observe: step => { if (step == "BackupCommitted") File.WriteAllText(Target, "race"); });
        Assert.Equal("NeedsReconciliation", result.State);
        Assert.Equal("race", File.ReadAllText(Target));
        Assert.Equal("wrong", File.ReadAllText(plan.Items.Single().Backup));
    }
    [Fact]
    public void RecoveryRejectsChangedFilesAndStaleReview()
    {
        var plan = PrepareRecovery();
        matches.Run(new());
        Assert.Throws<IOException>(() => Recovery.Apply(plan.Id));
        plan = Recovery.Preview([matches.Page().Single().Id], RecoveryAction.Copy);
        var i = plan.Items.Single();
        File.WriteAllText(i.Source, "987654321");
        File.SetLastWriteTimeUtc(i.Source, DateTime.FromFileTimeUtc(i.Original.Stamp.Modified));
        Assert.Equal("Failed", Recovery.Apply(plan.Id).State);
        Assert.False(File.Exists(Target));
    }
}
