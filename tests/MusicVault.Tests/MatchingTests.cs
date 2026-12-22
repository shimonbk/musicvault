using Microsoft.Data.Sqlite;
using System.Text;

namespace MusicVault.Tests;

[Collection("Desktop shell")]
public partial class MatchingTests : IDisposable
{
    readonly string temp = Directory.CreateTempSubdirectory("mv4-").FullName;
    readonly Vault vault;
    readonly long profile, collection, catalog, fills;
    readonly CatalogStore store;
    readonly MatchService matches;
    const string Sample = "123456789";
    const string Header = "Name,Bytes,CRC32,Directory\n";

    public MatchingTests()
    {
        vault = new Vault(PortableData.Prepare(temp));
        profile = vault.Create("Main");
        catalog = Root("Lists", RootKind.Catalog);
        collection = Root("Music", RootKind.Collection);
        fills = Root("Fills", RootKind.Fills);
        store = new(vault, profile, catalog);
        matches = vault.Matches(profile);
    }

    long Root(string name, RootKind kind) => vault.AddRoot(profile, kind, Directory.CreateDirectory(Path.Combine(temp, name)).FullName);
    string Write(string relative, string data = Sample)
    {
        var path = Path.Combine(temp, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, data);
        return path;
    }
    void Import(string rows = "track.mp3,9,CBF43926,Album", string header = Header)
    {
        Write("Lists/main.csv", header + rows);
        store.ImportTree(default, _ => { });
    }
    void Scan(long id, ScanMode mode = ScanMode.Full, string[]? algorithms = null)
    {
        using var control = new ScanControl();
        var p = vault.Scans(profile).Run(new(id, mode, algorithms ?? ["SHA256", "CRC32"]), control);
        Assert.True(p.State == "Completed", p.Detail);
    }
    void Sql(string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = PortableData.Prepare(temp), Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public void CorrectContentIsVerifiedOnlyOnceAndMatchingNeverTouchesTheTrack()
    {
        var path = Write("Music/Album/track.mp3");
        Write("Lists/second.csv", Header + "track.mp3,9,CBF43926,Album");
        Import();
        Scan(collection);
        var meta = (File.GetLastWriteTimeUtc(path), File.GetLastAccessTimeUtc(path), File.GetCreationTimeUtc(path), File.GetAttributes(path));
        using (var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var totals = matches.Run(new());
            Assert.Equal(2, totals.Raw);
            Assert.Equal(1, totals.Required);
            Assert.Equal(1, totals.Verified);
            var row = Assert.Single(matches.Page(MatchFilter.Verified, "second.csv"));
            Assert.Equal(2, matches.Memberships(row.Id).Count);
            Assert.Empty(row.Preview);
        }
        Assert.Equal(meta, (File.GetLastWriteTimeUtc(path), File.GetLastAccessTimeUtc(path), File.GetCreationTimeUtc(path), File.GetAttributes(path)));
        Assert.Equal(Sample, File.ReadAllText(path));
    }

    [Theory]
    [InlineData("Album/other.mp3", "Renamed")]
    [InlineData("Somewhere/track.mp3", "Misplaced")]
    [InlineData("Other/random.flac", "Rename + move")]
    [InlineData("Album/TRACK.mp3", "Renamed")]
    public void StrictSearchStillFindsCorrections(string path, string status)
    {
        Write("Music/" + path);
        Import();
        Scan(collection);
        var totals = matches.Run(new(DiscoveryMode.Strict, CaseSensitive: true));
        var row = Assert.Single(matches.Page());
        Assert.Equal(status, row.Status);
        Assert.Equal(1, totals.Correctable);
        Assert.Equal(0, totals.Extras);
        Assert.Contains(status switch
        {
            "Renamed" => "Rename",
            "Misplaced" => "Move",
            _ => status
        }, row.Preview);
        if (path.Contains("TRACK"))
            Assert.Contains("Case only", row.Flags);
    }

    [Theory]
    [InlineData("123", "Size mismatch")]
    [InlineData("987654321", "Checksum mismatch")]
    public void WrongDestinationIsDistinctFromMissing(string wrong, string status)
    {
        Write("Music/Album/track.mp3", wrong);
        Write("Fills/backup.flac");
        Import();
        Scan(collection);
        Scan(fills);
        var totals = matches.Run(new());
        var row = Assert.Single(matches.Page(MatchFilter.Mismatched));
        Assert.Equal(status, row.Status);
        Assert.Equal(0, totals.Missing);
        Assert.Equal(1, totals.Mismatched);
        Assert.Equal(1, totals.Fills);
        Assert.Contains("Back up", row.Preview);
        Assert.NotEmpty(row.ActualHashes);
    }

    [Fact]
    public void ChecksumOnlyWithDifferentSizeIsReviewOnly()
    {
        Import("track.mp3,11,CBF43926,Album");
        Write("Fills/different.flac");
        Scan(collection);
        Scan(fills);
        matches.Run(new());
        Assert.Equal(0, Assert.Single(matches.Page()).Candidates);
        var totals = matches.Run(new(DiscoveryMode.Checksum));
        var row = Assert.Single(matches.Page(MatchFilter.Missing));
        var candidate = Assert.Single(matches.Candidates(row.Id));
        Assert.True(candidate.ReviewOnly);
        Assert.Empty(row.Preview);
        Assert.Equal(1, totals.Unresolved);
        Assert.Throws<InvalidOperationException>(() => matches.Choose(row.Id, candidate.File.Id));
    }

    [Fact]
    public void AmbiguousWeakHitsAreNotResolvedByPriority()
    {
        Import();
        Write("Fills/a.mp3");
        Write("Fills/b.mp3", "987654321");
        Scan(collection);
        Scan(fills);
        // Inject colliding CRC metadata. Secondary SHA-256 evidence remains distinct.
        Sql("UPDATE file_hashes SET digest=X'CBF43926' WHERE algorithm='CRC32'");
        var totals = matches.Run(new());
        var row = Assert.Single(matches.Page(MatchFilter.Ambiguous));
        Assert.Equal("Ambiguous", row.Status);
        Assert.Equal(1, totals.Ambiguous);
        Assert.Empty(row.Preview);
        var manual = matches.Candidates(row.Id).Last();
        matches.Choose(row.Id, manual.File.Id);
        Assert.True(Assert.Single(matches.Page()).Manual);
        Assert.Equal(1, matches.Totals()!.Unresolved);
    }

    [Fact]
    public void PriorityPagingAndManualSelectionDoNotCopyAnything()
    {
        var extra = Root("Preferred", RootKind.Fills);
        vault.Prioritize(profile, extra);
        Write("Preferred/track.mp3");
        Write("Fills/track.mp3");
        Write("Fills/alt.mp3");
        Import();
        Scan(collection);
        Scan(fills);
        Scan(extra);
        var totals = matches.Run(new());
        var row = Assert.Single(matches.Page(MatchFilter.Fills));
        Assert.Equal(1, totals.Duplicates);
        Assert.Equal(0, totals.Ambiguous);
        Assert.Contains("Preferred", row.Source);
        var first = Assert.Single(matches.Candidates(row.Id, size: 1));
        var next = Assert.Single(matches.Candidates(row.Id, first, 1));
        Assert.NotEqual(first.File.Id, next.File.Id);
        using var snapshot = matches.Select(new());
        matches.Choose(row.Id, next.File.Id);
        Assert.Throws<IOException>(snapshot.Check);
        Assert.Equal(next.Path, Assert.Single(matches.Page()).Source);
        Assert.Empty(Directory.GetFiles(Path.Combine(temp, "Music"), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void NoScanQuickOfflineExcludedAndFailedNeverBecomeMissing()
    {
        Import();
        Write("Music/Album/track.mp3");
        Assert.Equal(0, matches.Run(new()).Missing);
        Scan(collection, ScanMode.Quick);
        matches.Run(new());
        Assert.Equal("Unverified", Assert.Single(matches.Page()).Status);
        using (var locked = File.Open(Path.Combine(temp, "Music/Album/track.mp3"), FileMode.Open, FileAccess.Read, FileShare.None))
        using (var control = new ScanControl())
        {
            var partial = vault.Scans(profile).Run(new(collection, ScanMode.Full, ["CRC32"]), control);
            Assert.Equal("Partial", partial.State);
        }
        Assert.Null(matches.Totals());
        matches.Run(new());
        Assert.Equal("Access error", Assert.Single(matches.Page()).Status);
        Directory.Move(Path.Combine(temp, "Music"), Path.Combine(temp, "Disconnected"));
        Assert.Equal(0, matches.Run(new()).Missing);
        Assert.Equal("Offline", Assert.Single(matches.Page()).Status);
    }

    [Fact]
    public void MultiPolicyPreservesMismatchEvidenceAndDiscoveryExtensionOption()
    {
        var sha = new string('F', 64);
        Import($"track.mp3,9,CBF43926,{sha},Album", "name,bytes,CRC32,SHA256,dir\n");
        Write("Music/Album/track.mp3");
        Write("Fills/track.FLAC");
        Scan(collection);
        Scan(fills);
        matches.Run(new(DiscoveryMode.MultiChecksum));
        Assert.Equal("Checksum mismatch", Assert.Single(matches.Page()).Status);
        matches.Run(new(DiscoveryMode.Strict, DigestPolicy.Selected, "CRC32", IgnoreExtension: true));
        var row = Assert.Single(matches.Page());
        Assert.Contains("Mismatch SHA256", row.Flags);
        Assert.Equal(2, row.Candidates);
        Assert.All(matches.Candidates(row.Id), x => Assert.True(x.ReviewOnly));
        matches.Run(new(Policy: DigestPolicy.Strongest));
        Assert.Equal("Checksum mismatch", Assert.Single(matches.Page()).Status);
    }

    [Fact]
    public void CatalogConflictAndProvisionalExtraDuplicates()
    {
        Write("Lists/second.csv", Header + "track.mp3,10,00000000,Album");
        Import();
        Write("Music/unrelated/a.txt", "not music");
        Write("Music/unrelated/b.txt", "not music");
        Scan(collection);
        var totals = matches.Run(new());
        Assert.Equal("Conflict", Assert.Single(matches.Page()).Status);
        Assert.Equal(2, totals.Extras);
        Assert.Equal(2, matches.Page(MatchFilter.RepeatedFiles).Count);
        Assert.Equal(2, matches.Page(MatchFilter.Extras).Count);
        Assert.Null(vault.Matches(vault.Create("Other")).Totals());
    }

    [Fact]
    public void CancelPreservesPreviousReportAndCatalogRefreshInvalidatesIt()
    {
        Import();
        Scan(collection);
        var totals = matches.Run(new());
        using var stop = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => matches.Run(new(DiscoveryMode.Strict), stop.Token, _ => stop.Cancel()));
        Assert.Equal(totals, matches.Totals());
        Import("other.flac,5,00000000,Elsewhere");
        Assert.Null(matches.Totals());
    }
    [Fact]
    public void ScopedRehashReplacesStaleEvidenceButNotWholeRootCoverage()
    {
        Import("track.mp3,9,CBF43926,Album\nother.mp3,9,CBF43926,Album");
        var file = Write("Music/Album/track.mp3");
        void Scoped()
        {
            using var control = new ScanControl();
            var result = vault.Scans(profile).Run(new(collection, ScanMode.Force, ["CRC32"], @"Album\track.mp3"), control);
            Assert.Equal("Completed", result.State);
        }
        Scoped();
        var first = matches.Run(new());
        Assert.Equal(1, first.Verified);
        Assert.Equal(0, first.Missing);
        Scan(collection);
        File.WriteAllText(file, "987654321");
        Scoped();
        var totals = matches.Run(new());
        Assert.Equal(0, totals.Verified);
        Assert.Equal(1, totals.Missing);
        Assert.Equal(1, totals.Mismatched);
    }

    [Fact]
    public void FailedFirstScanAndMetadataOnlyRemainInconclusive()
    {
        Import();
        var path = Write("Music/Album/track.mp3");
        using var control = new ScanControl();
        using (var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal("Partial", vault.Scans(profile).Run(new(collection, ScanMode.Full, ["CRC32"]), control).State);
        Assert.Equal(0, matches.Run(new()).Missing);
        Assert.Single(matches.Page(MatchFilter.Errors));
    }

    [Fact]
    public void ExcludedPathDoesNotCountAsMissing()
    {
        Import();
        Write("Music/Album/track.mp3");
        using var control = new ScanControl();
        var result = vault.Scans(profile).Run(new(collection, ScanMode.Full, ["CRC32"], Exclude: "*.mp3"), control);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(0, matches.Run(new()).Missing);
        Assert.Single(matches.Page(MatchFilter.Unverified));
    }

    [Fact]
    public void MissingDiscoveryNameModeAndStrictMultiPolicy()
    {
        string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(Sample)));
        Import($"track.mp3,9,CBF43926,{sha},Album", "name,bytes,CRC32,SHA256,dir\n");
        Write("Fills/track.wav");
        Scan(collection);
        Scan(fills);
        Assert.Equal(0, matches.Run(new(DiscoveryMode.ChecksumName)).Recoverable);
        var totals = matches.Run(new(DiscoveryMode.StrictMultiChecksum, IgnoreExtension: true));
        Assert.Equal(1, totals.Recoverable);
        Assert.Equal(0, totals.Verified);
        var row = Assert.Single(matches.Page(MatchFilter.Recoverable));
        Assert.Contains("Restore", row.Preview);
        Assert.Equal(1, row.Candidates);
    }

    [Fact]
    public void SelectedEditionOnlyAndBackupRoundTrip()
    {
        Write("Lists/live.csv", Header + "track.mp3,9,CBF43926,Album");
        Write("Lists/other.csv", Header + "other.mp3,9,00000000,Album");
        var rules = new Dictionary<string, ImportOptions>
        {
            ["live.csv"] = new(Edition: Edition.Selected, Group: "Edition"),
            ["other.csv"] = new(Edition: Edition.Alternative, Group: "Edition")
        };
        store.Refresh(default, _ => { }, rules);
        Write("Music/Album/track.mp3");
        Scan(collection);
        var totals = matches.Run(new());
        Assert.Equal(2, totals.Raw);
        Assert.Equal(1, totals.Required);
        Assert.Equal(1, totals.Verified);
        var scores = matches.Editions();
        Assert.Equal(1, scores.Single(x => x.Policy == Edition.Selected).Verified);
        Assert.Equal(0, scores.Single(x => x.Policy == Edition.Alternative).Verified);
        var backup = vault.Backup();
        vault.Delete(profile);
        Assert.Null(matches.Totals());
        using var plan = vault.PreviewRestore(backup);
        plan.Apply();
        Assert.Equal(totals, matches.Totals());
        Assert.Single(matches.Page());
    }

    [Fact]
    public void WindowRunsComparisonAndLoadsEvidence()
    {
        Import();
        Write("Music/Album/track.mp3");
        Scan(collection);
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
                var window = new MatchWindow(matches, "Test", false) { ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
                window.Show();
                window.UpdateLayout();
                var recovery = new RecoveryWindow(window, Recovery, MatchFilter.All, "", null, new()) { Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
                recovery.Show();
                recovery.UpdateLayout();
                Assert.False(((System.Windows.Controls.Button)recovery.FindName("Apply")).IsEnabled);
                recovery.Close();
                var button = (System.Windows.Controls.Button)window.FindName("RunButton");
                var grid = (System.Windows.Controls.DataGrid)window.FindName("Results");
                Assert.NotNull(grid.ContextMenu);
                Assert.Equal(System.Windows.Controls.DataGridSelectionMode.Extended, grid.SelectionMode);
                var frame = new System.Windows.Threading.DispatcherFrame();
                var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
                var watch = System.Diagnostics.Stopwatch.StartNew();
                bool requested = false;
                timer.Tick += (_, _) =>
                {
                    if (!requested && button.IsEnabled)
                    {
                        requested = true;
                        button.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    }
                    if ((requested && button.IsEnabled && grid.Items.Count == 1) || watch.Elapsed.TotalSeconds > 8)
                        frame.Continue = false;
                };
                timer.Start();
                System.Windows.Threading.Dispatcher.PushFrame(frame);
                timer.Stop();
                Assert.Single(grid.Items.Cast<MatchRow>());
                Assert.Contains("Verified", ((System.Windows.Controls.TextBox)window.FindName("Evidence")).Text);
                window.Close();
            }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "The matching window did not finish the desktop test.");
        Assert.Null(error);
    }
    [Fact]
    public void ComplementaryMembershipsRequireAllKnownDigests()
    {
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(Sample)));
        Write("Lists/sha.csv", "Name,Bytes,SHA256,Directory\ntrack.mp3,9," + sha + ",Album");
        Import();
        Write("Music/Album/track.mp3");
        Scan(collection, algorithms: ["CRC32"]);
        var partial = matches.Run(new());
        Assert.Equal(0, partial.Ambiguous);
        Assert.Contains("Not indexed SHA256", Assert.Single(matches.Page(MatchFilter.Unverified)).Flags);
        Scan(collection);
        var full = matches.Run(new());
        Assert.Equal(1, full.Required);
        Assert.Equal(1, full.Verified);
        Assert.Contains("SHA256:", Assert.Single(matches.Page()).Digests);
    }

    [Fact]
    public void PagedSourcesAreStableAndDoNotCreateACandidateTable()
    {
        Import();
        for (int i = 0; i < 105; i++)
            Write($"Fills/{i:000}.flac");
        Scan(collection);
        Scan(fills);
        matches.Run(new());
        var result = Assert.Single(matches.Page());
        Assert.Equal(105, result.Candidates);
        var first = matches.Candidates(result.Id);
        var last = matches.Candidates(result.Id, first.Last());
        Assert.Equal(100, first.Count);
        Assert.Equal(5, last.Count);
        Assert.Equal(105, first.Concat(last).Select(x => x.Path).Distinct().Count());
        Assert.Equal(first[0].Path, result.Source);
        Assert.Empty(vault.Matches(vault.Create("other")).Page());
    }

    [Fact]
    public void DifferentCatalogDestinationsCanShareContentWithoutProposingSourceRemoval()
    {
        Import("track.mp3,9,CBF43926,Album\ntrack.mp3,9,CBF43926,Second");
        Write("Music/Album/track.mp3");
        Scan(collection);
        var totals = matches.Run(new());
        Assert.Equal(2, totals.Required);
        Assert.Equal(1, totals.Verified);
        Assert.Contains("keep required source", Assert.Single(matches.Page(MatchFilter.Missing)).Preview);
    }

    [Fact]
    public void UnknownAlgorithmCannotPassAndMismatchMustKeepSeparateEvidence()
    {
        Import("track.mp3,9,CBF43926,Album", "Name,Bytes,Hash,Directory\n");
        Write("Music/Album/track.mp3");
        Scan(collection);
        Assert.Equal(0, matches.Run(new()).Verified);
        Assert.Single(matches.Page(MatchFilter.Unverified));
        Import("track.mp3,9,CBF43926,Album");
        Write("Music/Album/track.mp3", "987654321");
        Write("Fills/a");
        Write("Fills/b");
        Scan(collection);
        Scan(fills, algorithms: ["CRC32"]);
        var summary = matches.Run(new());
        Assert.Equal(1, summary.Ambiguous);
        Assert.Equal(1, summary.Mismatched);
        Assert.Equal(0, summary.Recoverable);
        Assert.Empty(Assert.Single(matches.Page(MatchFilter.Mismatched)).Preview);
    }

    public void Dispose() => Directory.Delete(temp, true);
}
