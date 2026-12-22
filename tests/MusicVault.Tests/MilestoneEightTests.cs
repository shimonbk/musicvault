using System.IO.Compression;
using System.Text;
using System.Xml;

namespace MusicVault.Tests;

public partial class MatchingTests
{
    [Theory]
    [InlineData(CatalogLayout.Album, @"Artist\Album.csv")]
    [InlineData(CatalogLayout.Artist, "Artist.csv")]
    [InlineData(CatalogLayout.AlbumFolder, @"Artist\Album\Catalog.csv")]
    [InlineData(CatalogLayout.Collection, "Collection.csv")]
    public void MilestoneEightGeneratorRoundTripsAndPreservesMetadata(CatalogLayout layout, string csv)
    {
        var path = Write("Music/Artist/Album/Disc 1/one,ש.flac");
        Write("Music/Artist/Album/Disc 2/file.bin", "123");
        Write("Music/Other/ignore.tmp");
        var stamp = (File.GetCreationTimeUtc(path), File.GetLastAccessTimeUtc(path), File.GetLastWriteTimeUtc(path), File.GetAttributes(path));
        var folder = Path.Combine(temp, "Generated");
        var options = new GenerateOptions(Path.Combine(temp, "Music"), folder, "CRC32,SHA256", layout, Delimiter: ";", ForwardSlash: true, Exclude: "*.tmp");
        var preview = vault.Generate(options);
        Assert.Equal(2, preview.Files);
        Assert.Equal(1, preview.Catalogs);
        Assert.Equal(1, preview.Excluded);
        Assert.False(Directory.Exists(folder));
        vault.Generate(options, approved: preview);
        Assert.Equal(stamp, (File.GetCreationTimeUtc(path), File.GetLastAccessTimeUtc(path), File.GetLastWriteTimeUtc(path), File.GetAttributes(path)));
        var output = File.ReadAllText(Path.Combine(folder, csv));
        Assert.Contains("CBF43926", output);
        Assert.Contains("Artist/Album/Disc 1", output);
        Assert.Throws<IOException>(() => vault.Generate(options, approved: preview));
        var id = vault.AddRoot(profile, RootKind.Catalog, folder);
        Assert.Equal(2, new CatalogStore(vault, profile, id).ImportTree(default, _ => { }));
        Scan(collection);
        Assert.Equal(2, matches.Run(new()).Verified);
    }

    [Fact]
    public void MilestoneEightGeneratorRejectsRacesAndNeverPublishesPartialResults()
    {
        var path = Write("Music/A/B/track.mp3");
        var options = new GenerateOptions(Path.Combine(temp, "Music"), Path.Combine(temp, "New"));
        var preview = vault.Generate(options);
        Assert.Throws<IOException>(() => vault.Generate(options with { Output = Path.Combine(temp, "Music", "Output") }));
        Assert.Throws<OperationCanceledException>(() => vault.Generate(options, new(true), approved: preview));
        using (var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<Exception>(() => vault.Generate(options, approved: preview));
        File.AppendAllText(path, "x");
        Assert.Throws<IOException>(() => vault.Generate(options, approved: preview));
        Assert.False(Directory.Exists(options.Output));
        Assert.Empty(Directory.EnumerateDirectories(temp, "*.partial"));
        var updated = vault.Generate(options);
        vault.Generate(options, approved: updated);
        Assert.StartsWith("track.mp3,10,", File.ReadAllText(Path.Combine(options.Output, "A", "B.csv")));
    }

    [Fact]
    public void MilestoneEightMissingManifestsPreserveMembershipFormatAndDifferentiateSources()
    {
        string header = "Directory;Bytes;CRC32;Name;Notes\r\n";
        string missing = "Artist/Album;9;cbf43926;missing.flac;\"a;b\"\r\n";
        string unknown = "Artist/Album;3;352441C2;other.bin;=formula\r\n";
        var path = Write("Lists/Artist/Album/Original.csv");
        File.WriteAllText(path, header + missing + unknown, Encoding.Unicode);
        Write("Lists/second.csv", Header + "missing.flac,9,CBF43926,Artist/Album");
        var original = File.ReadAllBytes(path);
        store.ImportTree(default, _ => { });
        Write("Fills/source.mp3");
        Scan(collection);
        Scan(fills);
        matches.Run(new());
        string output = Path.Combine(temp, "Missing");
        var options = new ReportOptions(output, ReportKind.MissingCatalogs, Filter: MatchFilter.Missing);
        Assert.Equal(3, vault.Export(profile, options));
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(output, "Artist", "Album", "Original.csv")));
        Assert.Equal(original, File.ReadAllBytes(path));
        var other = Path.Combine(temp, "Unresolved");
        Assert.Equal(1, vault.Export(profile, options with
        {
            Output = other,
            Filter = MatchFilter.Unresolved
        }));
        Assert.Equal(header + unknown, File.ReadAllText(Path.Combine(other, "Artist", "Album", "Original.csv")));
        Assert.False(File.Exists(Path.Combine(other, "second.csv")));
        Assert.Throws<IOException>(() => vault.Export(profile, options with { Output = Path.Combine(temp, "Lists", "copy") }));
    }

    [Fact]
    public void MilestoneEightReportsStreamEachKindAndProtectSpreadsheetCells()
    {
        Import("=song.mp3,9,CBF43926,Album");
        Write("Fills/source.mp3");
        Scan(collection);
        Scan(fills);
        matches.Run(new());
        Recovery.Preview([matches.Page().Single().Id], RecoveryAction.Copy);
        foreach (var kind in Enum.GetValues<ReportKind>().Where(k => k != ReportKind.MissingCatalogs))
        {
            var directory = Path.Combine(temp, kind.ToString());
            long n = vault.Export(profile, new(directory, kind));
            Assert.True(n > 0 || kind == ReportKind.Errors);
            Assert.True(File.Exists(Path.Combine(directory, kind + ".csv")));
        }
        using var writer = new StringWriter();
        ReportWriter.Csv(writer, [" =1+1", "@foo", "a,b", "\"", "normal"], ",", true);
        Assert.Equal("' =1+1,'@foo,\"a,b\",\"\"\"\",normal", writer.ToString().TrimEnd());
        var output = Path.Combine(temp, "Cancelled");
        Assert.ThrowsAny<OperationCanceledException>(() => vault.Export(profile, new(output), new(true)));
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public void MilestoneEightMillionRowWorkbookSplitsAtExcelLimitWithManifest()
    {
        using var file = new FileStream(Path.Combine(temp, "test.xlsx"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using (var csv = new StreamWriter(Stream.Null))
            for (int i = 0; i < 1048576; i++)
                ReportWriter.Csv(csv, ["=1+1"], ",", true);
        Assert.Equal(1048576, ReportWriter.Workbook(file, ["Header"], Enumerable.Repeat(new[] { "=1+1" }, 1048576)));
        file.Position = 0;
        using var zip = new ZipArchive(file);
        long Rows(int i)
        {
            using var stream = zip.GetEntry($"xl/worksheets/sheet{i}.xml")!.Open();
            using var xml = XmlReader.Create(stream);
            long count = 0;
            while (xml.Read())
            {
                if (xml.NodeType != XmlNodeType.Element)
                    continue;
                if (xml.LocalName == "f")
                    throw new InvalidDataException("Formula cell");
                if (xml.LocalName == "row")
                    count++;
            }
            return count;
        }
        Assert.Equal(1048576, Rows(1));
        Assert.Equal(2, Rows(2));
        Assert.Equal(3, Rows(3));
    }

    [Fact]
    public void MilestoneEightHeadlessJobsHonorLockProfileAndDisabledSchedules()
    {
        Write("Music/a.bin");
        vault.Create("Unrelated");
        var job = new Schedule(Guid.NewGuid(), "Test", collection, ScanMode.Full, "CRC32", "", Frequency.Weekly, DateTime.Now, true, false, false);
        vault.SavePreference("schedules", new[] { job }, profile);
        string[] args = ["scheduled", profile.ToString(), job.Id.ToString("N")];
        using var output = new StringWriter();
        using (PortableData.AcquireLock(PortableData.Prepare(temp)))
            Assert.Equal(4, Headless.Run(temp, args, output));
        Assert.Empty(vault.Scans(profile).Jobs());
        Assert.Equal(0, Headless.Run(temp, args, output));
        Assert.Equal(1, Assert.Single(vault.Scans(profile).Jobs()).Files);
        Assert.Equal("Unrelated", vault.Profiles().Single(x => x.Active).Name);
        vault.SavePreference("schedules", new[] { job with { Enabled = false } }, profile);
        Assert.Equal(4, Headless.Run(temp, args, output));
        Assert.Single(vault.Scans(profile).Jobs());
        Assert.Contains("Skipped", output.ToString());
        Assert.Equal(3, Headless.Run(temp, ["scan", "--profile", "Main", "--mode", "Bad"], output));
        Assert.Equal(2, Headless.Run(temp, args, output, new(true)));
        Assert.Equal(4, Headless.Run(temp, ["recover", "--profile", "Main"], output));
        Assert.Equal(0, Headless.Run(temp, ["jobs", "status", "--profile", "Main"], output));
        Assert.Equal(0, Headless.Run(temp, ["report", "export", "--profile", "Main", "--kind", "Scans", "--out", Path.Combine(temp, "Results")], output));
    }

    [Fact]
    public void MilestoneEightDryRunRevalidatesThePlanAndDoesNotWriteMusic()
    {
        var plan = PrepareRecovery();
        string[] args = ["recover", "--profile", "Main", "--plan", plan.Id.ToString(), "--dry-run"];
        Assert.Equal(0, Headless.Run(temp, args, TextWriter.Null));
        Assert.False(File.Exists(Target));
        Write("Fills/other.mp3", "changed");
        Assert.NotEqual(0, Headless.Run(temp, args, TextWriter.Null));
        Assert.False(File.Exists(Target));
        Assert.Equal("Planned", Recovery.History().Single().State);
    }

    [Fact]
    public void MilestoneEightSettingsRoundTripExcludesSecretsAndSchedules()
    {
        vault.Light = true;
        vault.SavePreference("schedules", new[] { "private-task" }, profile);
        vault.SavePreference("passwords", "private-value", profile);
        var view = new MatchView(MatchFilter.Verified, "Artist");
        vault.SavePreference("explorer", new MatchWindow.Views(view, new() { { "test", view } }), profile);
        var folder = Path.Combine(temp, "settings");
        SettingsBackup.Capture(vault, profile, new()
        {
            Font = 16
        }).Save(vault, folder);
        string path = Path.Combine(folder, "Settings.json");
        Assert.DoesNotContain("private-", File.ReadAllText(path));
        vault.Light = false;
        SettingsBackup.Read(path).Apply(vault, profile);
        Assert.True(vault.Light);
        Assert.Equal(16, vault.Preference<DesktopLayout>("desktop")!.Font);
        Assert.Equal("Artist", vault.Preference<MatchWindow.Views>("explorer", profile)!.Current.Query);
        File.WriteAllText(path, "{}");
        Assert.ThrowsAny<Exception>(() => SettingsBackup.Read(path));
    }
}
