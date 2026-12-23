using System.Text;
using Microsoft.Data.Sqlite;

namespace MusicVault.Tests;

public sealed class MilestoneTwoTests : IDisposable
{
    readonly string temp = Directory.CreateTempSubdirectory("mv2-").FullName;
    readonly string root;
    readonly Vault vault;
    readonly long profile, target;
    readonly CatalogStore store;
    const string Track = "song.flac,42,1234abcd,Artist\\Album";

    public MilestoneTwoTests()
    {
        root = Directory.CreateDirectory(Path.Combine(temp, "csv")).FullName;
        vault = new Vault(PortableData.Prepare(temp));
        profile = vault.Create("Test");
        target = vault.AddRoot(profile, RootKind.Collection, Path.Combine(temp, "Music"));
        store = new(vault, profile, vault.AddRoot(profile, RootKind.Catalog, root));
    }
    string Write(string source, string data = Track, Encoding? encoding = null)
    {
        var path = Path.Combine(root, source);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, data, encoding ?? new UTF8Encoding(false));
        return path;
    }
    RefreshResult Run(Dictionary<string, ImportOptions>? rules = null, bool force = false, bool review = false)
        => store.Refresh(default, _ => { }, rules, force, review);

    [Fact]
    public void HierarchyMembershipAndDuplicateCounts()
    {
        Write(@"Artist\Album.csv");
        Write(@"Artist\Album\Disc\Original.csv");
        Write("root.csv");
        Assert.Equal(3, Run().Parsed);
        Assert.Equal(2, store.Page(0, 250, @"Artist\").Count);
        Assert.Single(store.Page(0, 250, @"Artist\Album.csv"));
        Assert.All(store.Sources(), x => Assert.Contains("Duplicate", x.Note));
        Assert.Equal(new CatalogTotals(3, 1, 0, 1, 0, 0), store.Totals());
        Assert.All(store.Page(0), x => Assert.Contains("Ambiguous", x.Status));
    }

    [Theory]
    [InlineData(";", "utf-16")]
    [InlineData("|", "utf-16BE")]
    [InlineData("\t", "utf-8")]
    [InlineData(",", "windows-1255")]
    [InlineData(";", "windows-1252")]
    public void ReorderedHeadersAndRawQuotedValues(string separator, string encoding)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var name = encoding == "windows-1252" ? "café" : "שיר";
        var header = string.Join(separator, "directory", "MD5", "filename", "bytes", "CRC32C", "extra");
        var joiner = separator is "|" or "\t" ? "," : separator;
        var line = string.Join(separator, "", new string('A', 32), $"\"{name}{joiner}a.flac\"", "5000000000", "00abcdef", $"\"a{separator}\"\"b\r\nc\"");
        Write("data.csv", header + "\r\n" + line, Encoding.GetEncoding(encoding));
        var options = new ImportOptions(Encoding: encoding.StartsWith("windows") ? encoding : "Auto");
        var preview = store.Preview("data.csv", options, default);
        Assert.Equal(separator, preview.Format.Delimiter);
        Assert.True(preview.Format.Header);
        Run(new()
        {
            ["data.csv"] = options
        });
        var row = Assert.Single(store.Page(0));
        Assert.Equal(5000000000L, row.Bytes);
        Assert.Equal($"{name}{joiner}a.flac", row.Filename);
        Assert.Contains("CRC32C:00ABCDEF", row.Digests);
        Assert.Contains("MD5:", row.Digests);
        Assert.Contains($"a{separator}\"b\r\nc", System.Text.Json.JsonSerializer.Deserialize<string[]>(row.Raw)!);
    }

    [Fact]
    public void SkipForceMoveMissingAndOffline()
    {
        string file = Write("a.csv");
        Run();
        var prior = Assert.Single(store.Sources());
        Assert.Equal(1, Run().Skipped);
        Assert.Equal(1, Run(force: true).Parsed);
        var time = File.GetLastWriteTimeUtc(file);
        Write("a.csv", Track.Replace("42", "43"));
        File.SetLastWriteTimeUtc(file, time);
        Assert.Equal(1, Run().Parsed);
        Assert.Equal(43, Assert.Single(store.Page(0)).Bytes);
        File.Move(file, Path.Combine(root, "b.csv"));
        Assert.Equal(1, Run().Moved);
        Assert.Equal(prior.Id, Assert.Single(store.Sources()).Id);
        Directory.Move(root, root + "-off");
        Assert.ThrowsAny<IOException>(() => Run());
        Assert.True(Assert.Single(store.Sources()).Available);
        Directory.Move(root + "-off", root);
        File.Delete(Path.Combine(root, "b.csv"));
        Assert.Equal(1, Run().Missing);
        Assert.Contains("Unavailable", Assert.Single(store.Page(0)).Status);
        store.ForgetMissing(prior.Id);
        Assert.Empty(store.Page(0));
    }

    [Fact]
    public void ConfigPrecedenceAndForcedRevalidation()
    {
        const string file = @"A\B\demo.csv";
        Write(file);
        var rules = new Dictionary<string, ImportOptions>
        {
            ["*"] = new(Columns: "NAME,BYTES,CRC32,DIR"),
            [@"A\"] = new(Columns: "NAME,BYTES,CRC32C,DIR"),
            [@"A\B\"] = new(Columns: "NAME,BYTES,ADLER32,DIR")
        };
        Run(rules);
        Assert.StartsWith("ADLER32:", Assert.Single(store.Page(0)).Digests);
        rules[file] = new(Columns: "NAME,BYTES,XXH32,DIR");
        Assert.Equal(1, Run(rules).Parsed);
        Assert.StartsWith("XXHASH32:", Assert.Single(store.Page(0)).Digests);
        Assert.Equal(1, Run().Skipped);
        Assert.Equal(2, Assert.Single(store.Sources()).Generation);
    }

    [Fact]
    public void InvalidRowsAreDiagnosedAndCancellationIsAtomic()
    {
        Write("a.csv");
        Run();
        var before = store.Page(0);
        Write("a.csv", "x,1,not-hex,abc\ny,-1,00000000,def");
        var errors = store.Preview("a.csv", new(), default).Errors;
        Assert.Equal(2, errors.Count);
        Assert.Contains("column 3", errors[0]);
        Assert.Contains("column 2", errors[1]);
        Assert.Throws<InvalidDataException>(() => Run());
        Write("a.csv", string.Join("\n", Enumerable.Repeat(Track, 1100)));
        using var cancel = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => store.Refresh(cancel.Token, p => { if (p.Contains("512")) cancel.Cancel(); }));
        Assert.Equal(before, store.Page(0));
        Assert.Equal(1100, Run(review: true).Rows);
        Assert.Equal(before, store.Page(0));
        Run();
        var first = store.Page(0);
        Assert.Equal(250, first.Count);
        Assert.Equal(250, store.Page(first[^1].Id).Count);
    }

    [Fact]
    public void RequiredConflictsAndAlternativeSelection()
    {
        Write("A.csv");
        Write("B.csv", Track.Replace("42", "99"));
        Assert.Equal(1, Run(review: true).Conflicts);
        Assert.Empty(store.Page(0));
        Run();
        Assert.Equal(1, store.Totals().Conflicts);
        Assert.All(store.Page(0), r => Assert.Contains("Conflict", r.Status));
        var rules = new Dictionary<string, ImportOptions>
        {
            ["A.csv"] = new(Edition: Edition.Alternative, Group: "album"),
            ["B.csv"] = new(Edition: Edition.Alternative, Group: "album")
        };
        Assert.Throws<InvalidDataException>(() => Run(rules));
        rules["A.csv"] = rules["A.csv"] with
        {
            Edition = Edition.Selected
        };
        Run(rules);
        Assert.Equal(0, store.Totals().Conflicts);
        Assert.Equal(2, store.Totals().Raw);
        Assert.Contains("Alternative", store.Page(0).Single(r => r.Catalog == "B.csv").Status);
    }

    [Fact]
    public void LongestPrefixExplicitRootsCombinedAndCollision()
    {
        var id = vault.AddRoot(profile, RootKind.Collection, Path.Combine(temp, "other"));
        Write(@"Artist\Album\A.csv", Track);
        Run();
        Assert.Equal(1, store.Totals().Unmapped);
        var options = new ImportOptions(Layout: Layout.Combined, Destination: target);
        Assert.Equal(@"Artist\Album\song.flac", store.Preview(@"Artist\Album\A.csv", options, default).Rows.Single().Path.Relative);
        options = options with
        {
            Rules = $"Artist => wrong\nArtist\\Album => {id}|Right"
        };
        Write("B.csv", Track.Replace("song", "SONG"));
        Run(new()
        {
            ["*"] = options
        });
        Assert.Equal(1, store.Totals().Collisions);
        Assert.EndsWith(@"other\Right\song.flac", store.Page(0).Single(x => x.Filename == "song.flac").Destination);
    }

    [Theory]
    [InlineData("NUL.txt")]
    [InlineData(@"..\escape")]
    [InlineData(@"C:\absolute")]
    [InlineData(@"\\server\share")]
    [InlineData("track:stream")]
    [InlineData("artist.")]
    [InlineData("COM1")]
    public void UnsafeRelativePathsNeverPublish(string path)
    {
        Write("bad.csv", $"song,42,00000000,{path}");
        Assert.Throws<InvalidDataException>(() => Run());
        Assert.Empty(store.Page(0));
    }

    [Fact]
    public void DriveDirectoryUnderSelectedRootKeepsSpellingAndStripsRootOnce()
    {
        var roots = new Dictionary<long, string> { [7] = @"D:\Music" };
        var path = CatalogPaths.Resolve("list.csv", @"d:/MUSIC/Artist/Album/", "song.flac", new(), roots);
        Assert.Equal(@"Artist\Album\song.flac", path.Relative);
        Assert.Equal(@"D:\Music\Artist\Album\song.flac", path.Display);
        Assert.Equal("song.flac", CatalogPaths.Resolve("list.csv", @"D:\Music", "song.flac", new(), roots).Relative);
        roots[7] = @"D:\";
        Assert.Equal("song.flac", CatalogPaths.Resolve("list.csv", @"D:\", "song.flac", new(), roots).Relative);
    }

    [Fact]
    public void DriveCsvPreviewAndImportPreserveTheOriginalDirectory()
    {
        const string input = @"D:\Archive\Music\Sample Artist\Album\Disc 1\";
        var roots = new Dictionary<long, string> { [7] = @"D:\Archive\Music" };
        using var csv = new MemoryStream(Encoding.UTF8.GetBytes($"{input},song.flac,42,1234abcd"));
        var preview = Manifest.Read(csv, "test.csv", new(), roots, default);
        Assert.Empty(preview.Errors);
        var parsed = Assert.Single(preview.Rows);
        Assert.Equal(input, parsed.Directory);
        Assert.Equal(@"Sample Artist\Album\Disc 1\song.flac", parsed.Path.Relative);
        Assert.Equal(input + "song.flac", parsed.Path.Display);

        Write("old.csv", $"song.flac,42,1234abcd,{input}");
        var options = new ImportOptions(Rules: @"D:\Archive => Wrong" + "\n" + @"D:\Archive\Music\ =>");
        var mapped = Assert.Single(store.Preview("old.csv", options, default).Rows);
        Assert.Equal(Path.Combine(temp, "Music", parsed.Path.Relative), mapped.Path.Display);
        Run(new() { ["*"] = options });
        var row = Assert.Single(store.Page(0));
        Assert.Equal(input, row.Directory);
        Assert.Equal(mapped.Path.Display, row.Destination);
        Assert.Equal(1, Run().Skipped);
        Assert.False(Directory.Exists(Path.Combine(temp, "Music")));
    }

    [Fact]
    public void AbsoluteCsvPrefixesRespectExplicitCollectionSelection()
    {
        var roots = new Dictionary<long, string> { [1] = @"D:\Music", [2] = @"E:\Media" };
        Destination Resolve(ImportOptions options) =>
            CatalogPaths.Resolve("list.csv", @"D:\Music\Album\", "song.flac", options, roots);
        Assert.Throws<InvalidDataException>(() => Resolve(new()));
        Assert.Throws<InvalidDataException>(() => Resolve(new(Destination: 2)));
        Assert.Equal(@"D:\Music\Album\song.flac", Resolve(new(Destination: 1)).Display);
        Assert.Equal(@"E:\Media\Library\Album\song.flac", Resolve(new(Rules: @"D:\Music => 2|Library")).Display);
        Assert.Throws<InvalidDataException>(() => Resolve(new(Rules: @"D:\Music => 2|..\outside")));
        Assert.Throws<InvalidDataException>(() => Resolve(new(Rules: @"D:\Music => 2|C:\outside")));
        Assert.Throws<InvalidDataException>(() => Resolve(new(Rules: @"D:\Music => 99|")));
    }

    [Theory]
    [InlineData(@"D:\Music2\Album\")]
    [InlineData(@"D:\Music\..\outside")]
    [InlineData(@"D:\Music\Album:stream")]
    [InlineData(@"D:\Music\CON")]
    [InlineData(@"D:\Music\\Album")]
    [InlineData(@"D:Music\Album")]
    [InlineData(@"D:")]
    [InlineData(@"\\?\D:\Music\Album")]
    [InlineData(@"\\server\Music\Album")]
    public void DriveCsvNeverBypassesValidation(string directory)
    {
        var roots = new Dictionary<long, string> { [1] = @"D:\Music" };
        Assert.Throws<InvalidDataException>(() => CatalogPaths.Resolve("list.csv", directory, "song.flac", new(), roots));
    }

    [Fact]
    public void RestoreM2SnapshotRetainsMembershipAndRules()
    {
        Write("track.csv");
        Run(new()
        {
            ["*"] = new(Columns: "NAME,BYTES,CRC32,DIR")
        });
        var file = vault.Backup();
        vault.Delete(profile);
        using var plan = vault.PreviewRestore(file);
        plan.Apply();
        Assert.Single(store.Rules());
        Assert.Equal(1, Run().Skipped);
        Assert.StartsWith("CRC32:", Assert.Single(store.Page(0)).Digests);
    }
    [Fact]
    public void M1UpgradeAndRestoreKeepLegacyReferences()
    {
        var file = Path.Combine(temp, "legacy.db");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
            CREATE TABLE profiles(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL UNIQUE COLLATE NOCASE,
                createdUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, settingsVersion INTEGER NOT NULL DEFAULT 1,
                active INTEGER NOT NULL DEFAULT 0);
            CREATE UNIQUE INDEX active_profile ON profiles(active) WHERE active=1;
            CREATE TABLE roots(id INTEGER PRIMARY KEY AUTOINCREMENT, profile INTEGER NOT NULL REFERENCES profiles ON DELETE CASCADE,
                kind TEXT NOT NULL CHECK(kind IN ('Catalog','Collection','Fills')), path TEXT NOT NULL COLLATE NOCASE,
                priority INTEGER NOT NULL, UNIQUE(profile,kind,path));
            CREATE TABLE preferences(id INTEGER PRIMARY KEY CHECK(id=1), light INTEGER NOT NULL);
            INSERT INTO preferences VALUES(1,0);
            CREATE TABLE entries(id INTEGER PRIMARY KEY, rootId INTEGER NOT NULL REFERENCES roots ON DELETE CASCADE,
                source TEXT NOT NULL COLLATE NOCASE, filename TEXT NOT NULL, bytes INTEGER NOT NULL CHECK(bytes>=0),
                checksum TEXT NOT NULL, directory TEXT NOT NULL);
            CREATE INDEX ix_entries_page ON entries(rootId,id);
            CREATE INDEX ix_entries_source ON entries(rootId,source);
            CREATE INDEX ix_entries_hash ON entries(checksum,bytes);
            PRAGMA user_version=1;
            INSERT INTO profiles(name,active) VALUES('M1',1);
            INSERT INTO roots(profile,kind,path,priority) VALUES(1,'Catalog','C:\csv',1);
            INSERT INTO entries VALUES(1,1,'old.csv','a.flac',123,'12345678','album');
            """;
            command.ExecuteNonQuery();
        }
        var upgraded = new Vault(file);
        var backup = Assert.Single(Directory.GetFiles(Path.Combine(temp, "DbBackups"), "*.db"));
        var row = Assert.Single(new CatalogStore(upgraded, 1, 1).Page(0));
        Assert.Equal("a.flac", row.Filename);
        Assert.Contains("Legacy", row.Status);
        using var restore = vault.PreviewRestore(backup);
        restore.Apply();
        Assert.Equal(row, Assert.Single(new CatalogStore(vault, 1, 1).Page(0)));
    }

    [Fact]
    public void ChangedRootInvalidatesDestinationsAndNoImplicitSelection()
    {
        Write("a.csv");
        Run();
        Assert.Equal(1, store.Totals().Destinations);
        var id = vault.AddRoot(profile, RootKind.Collection, Path.Combine(temp, "second"));
        Assert.Equal("", Assert.Single(store.Page(0)).Destination);
        Run();
        Assert.Equal(1, store.Totals().Unmapped);
        vault.RemoveRoot(profile, id);
        Run();
        Assert.Equal(1, store.Totals().Destinations);
    }

    [Fact]
    public void TaggedHashesAndHeaderlessColumnInference()
    {
        Write("other.csv", "ABCD1234,Album,123,song.mp3");
        var row = Assert.Single(store.Preview("other.csv", new(), default).Rows);
        Assert.Equal("song.mp3", row.Filename);
        Assert.Contains("Ambiguous", row.Status);
        Write("tagged.csv", "a,1,CRC32C:12345678,\nb,2,MD5:00000000000000000000000000000001,");
        Run();
        Assert.Contains(store.Page(0), x => x.Digests.StartsWith("CRC32C:"));
        Assert.Contains(store.Page(0), x => x.Digests.StartsWith("MD5:"));
    }

    [Fact]
    public void RootRefreshFailureCannotPartiallyPublishEarlierFiles()
    {
        Write("a.csv");
        Run();
        var original = store.Page(0);
        Write("a.csv", Track.Replace("42", "50"));
        Write("z.csv", "bad");
        Assert.Throws<InvalidDataException>(() => Run());
        Assert.Equal(original, store.Page(0));
        Assert.Equal(1, Assert.Single(store.Sources()).Generation);
    }

    public void Dispose() => Directory.Delete(temp, true);
}
