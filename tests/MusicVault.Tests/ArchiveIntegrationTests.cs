using System.IO.Compression;
using System.Text;

namespace MusicVault.Tests;

public partial class MatchingTests
{
    [Fact]
    public void ArchiveCandidateExtractsNestedEntryWithBackupAndSafeUndo()
    {
        Import();
        var path = Path.Combine(temp, "Fills", "set.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var stream = zip.CreateEntry("disk.zip").Open())
        using (var inner = new ZipArchive(stream, ZipArchiveMode.Create))
        using (var w = new StreamWriter(inner.CreateEntry("album/track.mp3").Open()))
            w.Write(Sample);
        var before = ProtectedFiles.Inspect(path);
        Write("Music/Album/track.mp3", "old");
        Scan(collection);
        Scan(fills);
        var service = vault.Archives(profile);
        service.Scan(fills, false, default);
        Assert.Equal(0, matches.Run(new()).Recoverable);
        service.Scan(fills, true, default);
        var set = service.Page(fills).Single();
        Assert.Equal("Verified", set.State);
        Assert.Equal(2, service.Page(fills, set.Id).Count);
        var disk = Assert.Single(service.Page(fills, set.Id, parent: ""));
        Assert.Contains("track.mp3", Assert.Single(service.Page(fills, set.Id, parent: disk.Key)).Path);
        Assert.Equal(1, matches.Run(new()).Recoverable);
        var row = matches.Page().Single();
        var choice = matches.Candidates(row.Id).Single();
        Assert.Equal("Archive", choice.Source);
        matches.Choose(row.Id, choice.File.Id);
        Assert.Throws<IOException>(() => Recovery.Preview([row.Id], RecoveryAction.HardLink));
        var plan = Recovery.Preview([row.Id], RecoveryAction.Move);
        Assert.Equal("Extract copy", plan.Items.Single().Description);
        Assert.Equal("old", File.ReadAllText(Target));
        Assert.Equal("Completed", Recovery.Apply(plan.Id, true).State);
        Assert.Equal(Sample, File.ReadAllText(Target));
        Assert.Equal("Undone", Recovery.Undo(plan.Id).State);
        Assert.Equal("old", File.ReadAllText(Target));
        ProtectedFiles.Check(before, ProtectedFiles.Inspect(path));
    }

    [Fact]
    public void ArchiveChangedAfterPreviewIsNeverPublished()
    {
        Import();
        string path = Path.Combine(temp, "Fills", "sample.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var w = new StreamWriter(zip.CreateEntry("track.mp3").Open()))
            w.Write(Sample);
        Scan(collection);
        var archives = vault.Archives(profile);
        archives.Scan(fills, true, default);
        matches.Run(new());
        var plan = Recovery.Preview([matches.Page().Single().Id], RecoveryAction.Copy);
        File.WriteAllText(path, "corrupt");
        Assert.Throws<IOException>(() => Recovery.Apply(plan.Id));
        Assert.False(File.Exists(Target));
        Assert.Equal(0, matches.Run(new()).Recoverable);
        Assert.Equal("Changed", archives.Page(fills).Single().State);
        archives.Scan(fills, true, default);
        Assert.Equal("Corrupt", archives.Page(fills).Single().State);
    }

    [Fact]
    public void ArchivePasswordScopesAreProtectedAndRevocable()
    {
        var archives = vault.Archives(profile);
        var second = vault.Archives(vault.Create("Other"));
        var secret = Guid.NewGuid().ToString();
        archives.Remember(PasswordScope.Profile, "", secret);
        archives.Remember(PasswordScope.Global, "", "shared-test");
        Assert.Equal(2, archives.Passwords().Count);
        var global = Assert.Single(second.Passwords());
        Assert.DoesNotContain(secret, Encoding.UTF8.GetString(File.ReadAllBytes(vault.Backup())));
        archives.Forget(global.Id);
        Assert.Empty(second.Passwords());
        Assert.Equal(secret, LocalSecrets.Read(LocalSecrets.Protect(secret)));
    }
}

public class FixtureTheoryAttribute : TheoryAttribute
{
    public FixtureTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("MV_TEST_ARCHIVES") == null)
            Skip = "Run tests/Get-ArchiveFixtures.ps1 for the pinned RAR and ZIP64 matrix.";
    }
}
public class ArchiveFixtureTests
{
    [FixtureTheory]
    [InlineData("Rar4.rar")]
    [InlineData("Rar5.rar")]
    [InlineData("Rar.solid.rar")]
    [InlineData("Rar.multi.solid.part*.rar")]
    [InlineData("Rar4.multi.part*.rar")]
    [InlineData("Rar.encrypted_filesAndHeader.rar")]
    [InlineData("Rar5.encrypted_filesAndHeader.rar")]
    [InlineData("Zip.zip64.zip")]
    public void ArchiveMatrixUpstream(string pattern)
    {
        var temp = Directory.CreateTempSubdirectory("mv-rar-").FullName;
        try
        {
            var fixtures = Environment.GetEnvironmentVariable("MV_TEST_ARCHIVES")!;
            var vault = new Vault(PortableData.Prepare(temp));
            var profile = vault.Create("Test");
            var folder = Directory.CreateDirectory(Path.Combine(temp, "fills")).FullName;
            foreach (var f in Directory.GetFiles(fixtures, pattern))
                File.Copy(f, Path.Combine(folder, Path.GetFileName(f)));
            var id = vault.AddRoot(profile, RootKind.Fills, folder);
            var service = vault.Archives(profile);
            if (pattern.Contains("encrypted"))
            {
                service.Scan(id, true, default);
                Assert.Equal("Encrypted", service.Page(id).Single().State);
                service.Remember(PasswordScope.Root, folder, "test");
            }
            Assert.Equal(1, service.Scan(id, true, default));
            var group = Assert.Single(service.Page(id));
            if (pattern == "Zip.zip64.zip")
            {
                // This DotNetZip sample has invalid ZIP64 extra fields, reported as Headers Error by 7-Zip.
                Assert.Equal("Corrupt", group.State);
                return;
            }
            Assert.Equal("Verified", group.State);
            var rows = service.Page(id, group.Id);
            Assert.NotEmpty(rows);
            Assert.All(rows, e => Assert.Contains("SHA256:", e.Digests));
            if (pattern.Contains('*'))
            {
                File.Delete(Directory.GetFiles(folder).Order().ElementAt(2));
                service.Scan(id, true, default);
                Assert.Equal("MissingPart", Assert.Single(service.Page(id)).State);
            }
        }
        finally { Directory.Delete(temp, true); }
    }
}
