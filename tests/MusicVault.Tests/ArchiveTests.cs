using System.Diagnostics;
using System.IO.Compression;

namespace MusicVault.Tests;

public class ArchiveTests : IDisposable
{
    readonly string temp = Directory.CreateTempSubdirectory("mv6-").FullName;
    string Data => Path.Combine(temp, "Data");
    string Source => Path.Combine(temp, "Source");
    public ArchiveTests()
    {
        PortableData.Prepare(temp);
        Directory.CreateDirectory(Source);
        File.WriteAllText(Path.Combine(Source, "one.txt"), "123456789");
        File.WriteAllText(Path.Combine(Source, "two.txt"), "second");
    }
    public void Dispose() => Directory.Delete(temp, true);

    void Create(string file, string switches = "", string? password = null)
    {
        using var p = Process.Start(new ProcessStartInfo(SevenZip.Executable, $"a {switches} {file} one.txt two.txt")
        {
            WorkingDirectory = Source,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        })!;
        if (password != null)
        {
            p.StandardInput.WriteLine(password);
            p.StandardInput.WriteLine(password);
        }
        p.StandardInput.Close();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, output);
    }
    List<ArchiveEntry> Read(string? password = null, ArchiveLimits? limits = null, bool verify = true)
    {
        var group = Assert.Single(ArchiveGroup.Group(Directory.GetFiles(Source)));
        var root = ProtectedFiles.Root(Source);
        using var work = new ArchiveWorkspace(Data, limits ?? new(), default);
        var staged = work.Stage(root, ArchiveGroup.Inspect(root, group, default));
        return new ArchiveReader(new SevenZip()).Read(work, staged, group.Main, password == null ? [] : [password], [], verify);
    }

    [Theory]
    [InlineData("test.zip", "")]
    [InlineData("test.7z", "-ms=on")]
    [InlineData("test.7z", "-ms=on -v80b")]
    [InlineData("test.zip", "-v80b")]
    public void ArchiveMatrix(string file, string options)
    {
        Create(file, options);
        Assert.All(Read(verify: false), e => Assert.Equal(ArchiveState.Listed, e.State));
        var entries = Read();
        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, e => e.Digests.Contains("CRC32:CBF43926"));
        Assert.All(entries, e => Assert.Equal(ArchiveState.Verified, e.State));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(Data, "Temp")));
    }
    [Theory]
    [InlineData("test.zip", "-mem=AES256 -p")]
    [InlineData("test.7z", "-mhe=on -p")]
    public void ArchiveEncryption(string name, string flags)
    {
        const string test = "only-a-test";
        Create(name, flags, test);
        if (name.EndsWith(".zip"))
            Assert.All(Read(), e => Assert.Equal(ArchiveState.Encrypted, e.State));
        else
            Assert.Equal(ArchiveState.Encrypted, Assert.Throws<ArchiveError>(() => Read()).State);
        Assert.Equal(ArchiveState.IncorrectPassword, Assert.Throws<ArchiveError>(() => Read("incorrect")).State);
        Assert.All(Read(test), e => Assert.Equal(ArchiveState.Verified, e.State));
    }
    [Fact]
    public void ArchiveRetrySessionAndCredentialPrecedence()
    {
        Create("locked.7z", "-mhe=on -p", "fixture-only");
        var db = PortableData.Prepare(temp);
        var vault = new Vault(db);
        var profile = vault.Create("Main");
        var root = vault.AddRoot(profile, RootKind.Fills, Source);
        var archives = vault.Archives(profile);
        var path = Path.Combine(Source, "locked.7z");
        archives.Scan(root, true, default, path, "fixture-only");
        Assert.Equal("Verified", archives.Page(root).Single().State);
        Assert.Empty(archives.Passwords());
        archives = new Vault(db).Archives(profile);
        archives.Scan(root, true, default, path, force: true);
        Assert.Equal("Encrypted", archives.Page(root).Single().State);
        archives.Remember(PasswordScope.Root, Source, "fixture-only");
        archives.Remember(PasswordScope.Archive, path, "incorrect");
        archives.Scan(root, true, default, path, force: true);
        Assert.Equal("Verified", archives.Page(root).Single().State);
    }

    [Fact]
    public void ArchiveValidZip64Directory()
    {
        Create("valid.zip");
        var path = Path.Combine(Source, "valid.zip");
        var file = File.ReadAllBytes(path);
        int offset = file.Length - 22;
        Assert.Equal(0x06054b50, BitConverter.ToInt32(file, offset));
        using (var w = new BinaryWriter(File.Create(path)))
        {
            w.Write(file, 0, offset);
            w.Write(0x06064b50);
            w.Write(44L);
            w.Write((short)45);
            w.Write((short)45);
            w.Write(0);
            w.Write(0);
            w.Write(2L);
            w.Write(2L);
            w.Write((long)BitConverter.ToUInt32(file, offset + 12));
            w.Write((long)BitConverter.ToUInt32(file, offset + 16));
            w.Write(0x07064b50);
            w.Write(0);
            w.Write((long)offset);
            w.Write(1);
            w.Write(0x06054b50);
            w.Write(0);
            w.Write(-1);
            w.Write(-1);
            w.Write(-1);
            w.Write((short)0);
        }
        Assert.Equal(2, Read().Count(e => e.State == ArchiveState.Verified));
    }
    [Fact]
    public void ArchiveLimitsAndTraversal()
    {
        Create("test.zip");
        foreach (var limit in new ArchiveLimits[] { new(Count: 1), new(Entry: 6), new(Expanded: 10), new(Temporary: 1) })
            Assert.Equal(ArchiveState.LimitExceeded, Assert.Throws<ArchiveError>(() => Read(limits: limit)).State);
        using (var zip = ZipFile.Open(Path.Combine(Source, "test.zip"), ZipArchiveMode.Update))
            zip.CreateEntry("../bad.txt");
        Assert.Equal(ArchiveState.Unsafe, Assert.Throws<ArchiveError>(() => Read()).State);
        Assert.False(File.Exists(Path.Combine(temp, "bad.txt")));
    }
    [Fact]
    public void ArchiveMissingLastSplitVolume()
    {
        Create("split.7z", "-v80b");
        File.Delete(Directory.GetFiles(Source, "split.7z.*").Order().Last());
        Assert.Equal(ArchiveState.MissingPart, Assert.Throws<ArchiveError>(() => Read()).State);
    }

    [Fact]
    public void ArchiveNestedMultipart()
    {
        Create("nested.7z", "-ms=on -v80b");
        var parts = Directory.GetFiles(Source, "nested.7z.*");
        using (var zip = ZipFile.Open(Path.Combine(Source, "outer.zip"), ZipArchiveMode.Create))
            foreach (var part in parts)
                zip.CreateEntryFromFile(part, Path.GetFileName(part));
        foreach (var part in parts)
            File.Delete(part);
        var nested = Read().Where(e => e.Key.Count(c => c == '/') == 2).ToArray();
        Assert.Equal(2, nested.Length);
        Assert.All(nested, e => Assert.Equal(ArchiveState.Verified, e.State));
    }

    [Fact]
    public void ArchiveExpansionCancellationAndCleanup()
    {
        using (var zip = ZipFile.Open(Path.Combine(Source, "large.zip"), ZipArchiveMode.Create))
        using (var stream = zip.CreateEntry("compressible").Open())
            stream.Write(new byte[100000]);
        Assert.Equal(ArchiveState.LimitExceeded, Assert.Throws<ArchiveError>(() => Read(limits: new(Ratio: 2))).State);
        var vault = new Vault(PortableData.Prepare(temp));
        var profile = vault.Create("Main");
        var id = vault.AddRoot(profile, RootKind.Fills, Source);
        var archives = vault.Archives(profile);
        archives.Scan(id, false, default);
        var before = archives.Page(id).Single();
        using var c = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => archives.Scan(id, true, c.Token, progress: _ => c.Cancel()));
        Assert.Equal(before, archives.Page(id).Single());
        var folder = Directory.CreateDirectory(Path.Combine(Data, "Temp", "mv-" + Guid.NewGuid().ToString("N"))).FullName;
        var ticket = folder + ".lease";
        File.WriteAllText(ticket, Convert.ToBase64String(LocalSecrets.Protect(folder)));
        File.WriteAllText(Path.Combine(folder, Guid.NewGuid().ToString("N") + ".bin"), "staged");
        ArchiveWorkspace.Cleanup(Data);
        Assert.False(Directory.Exists(folder));
        Assert.False(File.Exists(ticket));
    }

    [Theory]
    [InlineData("C:/unsafe.txt", 0)]
    [InlineData("aux.mp3", 0)]
    [InlineData("file:stream", 0)]
    [InlineData("link", 0xA1FF)]
    public void ArchiveRejectsDevicePathsStreamsAndLinks(string name, int mode)
    {
        using (var zip = ZipFile.Open(Path.Combine(Source, "bad.zip"), ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry(name);
            entry.ExternalAttributes = mode << 16;
            using var writer = new StreamWriter(entry.Open());
            writer.Write("target");
        }
        Assert.Equal(ArchiveState.Unsafe, Assert.Throws<ArchiveError>(() => Read()).State);
    }

    [Fact]
    public void ArchiveNestedAndDuplicates()
    {
        using (var zip = ZipFile.Open(Path.Combine(Source, "test.zip"), ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(Path.Combine(Source, "one.txt"), "same");
            zip.CreateEntryFromFile(Path.Combine(Source, "two.txt"), "same");
            using var stream = zip.CreateEntry("inner.zip").Open();
            using var inner = new ZipArchive(stream, ZipArchiveMode.Create);
            inner.CreateEntryFromFile(Path.Combine(Source, "one.txt"), "track");
        }
        var entries = Read();
        Assert.Equal(4, entries.Select(e => e.Key).Distinct().Count());
        Assert.Contains(entries, e => e.Key == "/3/1" && e.Digests.Contains("CBF43926"));
        Assert.Contains(Read(limits: new(Depth: 1)), e => e.State == ArchiveState.LimitExceeded);
    }
}
