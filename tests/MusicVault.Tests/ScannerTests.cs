using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace MusicVault.Tests;

[Collection("Desktop shell")]
public sealed class ScannerTests : IDisposable
{
    readonly string temp = Directory.CreateTempSubdirectory("mv3-").FullName;
    readonly Vault vault;
    readonly ScanService service;
    readonly long profile, root;
    readonly string folder, track;
    readonly ScanOptions options;

    public ScannerTests()
    {
        folder = Directory.CreateDirectory(Path.Combine(temp, "Music")).FullName;
        track = Path.Combine(folder, "track.mp3");
        File.WriteAllText(track, "123456789");
        vault = new Vault(PortableData.Prepare(temp));
        profile = vault.Create("Main");
        root = vault.AddRoot(profile, RootKind.Collection, folder);
        service = vault.Scans(profile);
        options = new(root, ScanMode.Incremental, ["CRC32", "SHA256"]);
    }
    ScanProgress Run(ScanOptions? config = null)
    {
        using var control = new ScanControl();
        return service.Run(config ?? options, control);
    }

    [Fact]
    public void ReadOnlyHashAndCacheRespectMetadataAndScope()
    {
        File.SetLastWriteTimeUtc(track, new DateTime(2011, 3, 4, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastAccessTimeUtc(track, new DateTime(2012, 3, 4, 0, 0, 0, DateTimeKind.Utc));
        static object Metadata(string file) => (File.GetCreationTimeUtc(file), File.GetLastWriteTimeUtc(file),
            File.GetLastAccessTimeUtc(file), File.GetAttributes(file));
        var before = Metadata(track);
        var first = Run();
        Assert.True(first.State == "Completed", first.Detail + " " + string.Join(" ", service.Page(first.Job, events: true)));
        Assert.Equal(9, first.Bytes);
        Assert.Contains("CRC32:CBF43926", Assert.Single(service.Page(first.Job)).Digests);
        var second = Run();
        Assert.Equal(2, second.Hits);
        Assert.Equal(0, second.Bytes);
        Assert.Contains($"[job {first.Job}]", Assert.Single(service.Page(second.Job)).Digests);
        Assert.Equal("Cached", Assert.Single(service.Page(second.Job)).Status);
        var extra = Run(options with
        {
            Algorithms = ["CRC32", "MD5"]
        });
        Assert.Equal(1, extra.Hits);
        Assert.Equal(9, extra.Bytes);
        var scoped = Run(options with
        {
            Mode = ScanMode.Force,
            Relative = "track.mp3"
        });
        Assert.Equal(9, scoped.Bytes);
        Assert.Equal(extra.Job, service.Active(root));
        Assert.Equal(before, Metadata(track));
        Assert.Equal("123456789", File.ReadAllText(track));
        File.WriteAllText(track, "changed");
        var changed = Run();
        Assert.Equal(0, changed.Hits);
        Assert.Equal(7, changed.Bytes);
        Assert.Empty(vault.Scans(vault.Create("Other")).Page(first.Job));
    }

    [Fact]
    public void QuickExclusionsLockedAndOfflineDoNotPublishIncompleteResults()
    {
        File.WriteAllText(Path.Combine(folder, "note.txt"), "text");
        var first = Run(options with
        {
            Mode = ScanMode.Quick,
            Algorithms = []
        });
        Assert.Equal(2, first.Files);
        Assert.All(service.Page(first.Job), x => Assert.Equal("Metadata only", x.Status));
        var filtered = Run(options with
        {
            Exclude = "*.txt"
        });
        Assert.Equal(1, filtered.Skipped);
        Assert.Equal(1, filtered.Files);
        using (var locked = File.Open(track, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var partial = Run();
            Assert.Equal("Partial", partial.State);
            Assert.NotEmpty(service.Page(partial.Job, events: true));
        }
        Directory.Move(folder, folder + "-offline");
        Assert.Equal("Failed", Run().State);
        Assert.Equal(first.Job, service.Active(root));
        Directory.CreateDirectory(folder);
        Assert.Equal("Failed", Run().State);
        Assert.Equal(first.Job, service.Active(root));
    }

    [Fact]
    public async Task PauseResumeCancelAndRestart()
    {
        var before = Run();
        using var control = new ScanControl();
        control.Pause();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scan = Task.Run(() => service.Run(options, control, p => { if (p.State == "Paused") paused.TrySetResult(); }));
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(scan.IsCompleted);
        control.Resume();
        Assert.Equal("Completed", (await scan).State);
        var prior = service.Active(root);
        Assert.NotEqual(before.Job, prior);
        using var cancel = new ScanControl();
        var stopped = service.Run(options, cancel, p => cancel.Cancel());
        Assert.Equal("Cancelled", stopped.State);
        Assert.Equal(prior, service.Active(root));
        var restarted = Run(service.Jobs().First().Options);
        Assert.Equal("Completed", restarted.State);
    }

    [Fact]
    public void FillsAndCatalogScopesUseSelectedMetadata()
    {
        var catalog = Directory.CreateDirectory(Path.Combine(temp, "catalog")).FullName;
        File.WriteAllText(Path.Combine(catalog, "demo.csv"), "Name,Size,CRC32,Directory\ntrack.mp3,9,CBF43926,");
        var catalogId = vault.AddRoot(profile, RootKind.Catalog, catalog);
        new CatalogStore(vault, profile, catalogId).ImportTree(default, _ => { });
        Assert.Equal(["CRC32"], service.CatalogAlgorithms());
        File.WriteAllText(Path.Combine(folder, "other.bin"), "x");
        var scoped = Run(options with
        {
            CatalogRoot = catalogId,
            CatalogScope = "demo.csv"
        });
        Assert.Equal(1, scoped.Files);
        Assert.Equal(0, service.Active(root));
        var fills = vault.AddRoot(profile, RootKind.Fills, folder);
        var smart = Run(options with
        {
            RootId = fills,
            Mode = ScanMode.SmartFills
        });
        Assert.Equal(2, smart.Files);
        Assert.Equal(9, smart.Bytes);
        Assert.Equal(10, Run(options with
        {
            RootId = fills,
            Mode = ScanMode.IndexFills
        }).Bytes);
    }

    [Fact]
    public void ManyFilesPageRestoreAndDelete()
    {
        for (int i = 0; i < 300; i++)
            File.WriteAllBytes(Path.Combine(folder, i + ".bin"), [(byte)i]);
        var scan = Run();
        var first = service.Page(scan.Job);
        Assert.Equal(250, first.Count);
        Assert.Equal(51, service.Page(scan.Job, first[^1].Id).Count);
        var backup = vault.Backup();
        vault.Delete(profile);
        Assert.Empty(service.Jobs());
        using var restore = vault.PreviewRestore(backup);
        restore.Apply();
        Assert.Equal(scan.Job, service.Active(root));
        Assert.Equal(602, Run().Hits);
    }

    [Fact]
    public void ExplicitChecksumEncodingsAndOverflow()
    {
        Assert.Equal("00000001", DigestText.Canonical("CRC32", "dec:1", 8));
        Assert.Equal("00000001", DigestText.Canonical("CRC32", "base64:AAAAAQ==", 8));
        Assert.Equal("666F6F", DigestText.Canonical("MD5", "base32:MZXW6===", 32));
        using var stream = new MemoryStream("name,bytes,CRC32\ntrack,1,dec:4294967296"u8.ToArray());
        Assert.Single(Manifest.Read(stream, "demo.csv", new(), new Dictionary<long, string>(), default).Errors);
    }

    [Fact]
    public void InterruptedCheckpointRequiresExplicitRestartAndRevalidation()
    {
        File.WriteAllText(Path.Combine(folder, "other.flac"), "other");
        var scan = Run();
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = PortableData.Prepare(temp), Pooling = false }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "DELETE FROM scan_heads; UPDATE scan_jobs SET state='Running',ended=NULL;";
            cmd.ExecuteNonQuery();
        }
        vault.InterruptAbandonedJobs();
        Assert.Equal("Interrupted", Assert.Single(service.Jobs()).State);
        Assert.Equal(0, service.Active(root));
        File.WriteAllText(track, "different content");
        var restarted = Run(options with
        {
            Checkpoint = scan.Job
        });
        Assert.Equal(2, restarted.Hits);
        Assert.Equal(17, restarted.Bytes);
        Assert.Equal(restarted.Job, service.Active(root));
    }

    [Fact]
    public void ForceWithPreservedMetadataDoesNotResurrectAnOlderAlgorithm()
    {
        var time = File.GetLastWriteTimeUtc(track);
        Run();
        File.WriteAllText(track, "987654321");
        File.SetLastWriteTimeUtc(track, time);
        var forced = Run(options with
        {
            Mode = ScanMode.Force,
            Algorithms = ["CRC32"]
        });
        Assert.Equal(9, forced.Bytes);
        var next = Run();
        Assert.Equal(1, next.Hits);
        Assert.Equal(9, next.Bytes);
        Assert.Contains(Convert.ToHexString(SHA256.HashData("987654321"u8)), Assert.Single(service.Page(next.Job)).Digests);
    }

    [Fact]
    public void AppDataAndTraversalCannotBeScanned()
    {
        var app = vault.AddRoot(profile, RootKind.Collection, temp);
        var scan = Run(options with
        {
            RootId = app,
            Mode = ScanMode.Quick
        });
        Assert.Equal(1, scan.Files);
        Assert.Contains(service.Page(scan.Job, events: true), x => x.Path == "Data");
        Assert.Equal("Partial", Run(options with
        {
            Relative = @"..\Data"
        }).State);
    }

    [Fact]
    public void WindowStartsQuickScanAndDisplaysHistory()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
                var roots = vault.Roots(profile);
                var window = new ScanWindow(service, roots, roots[0], "", false) { ShowActivated = false, Opacity = 0, ShowInTaskbar = false };
                window.Show();
                window.UpdateLayout();
                var mode = (System.Windows.Controls.ComboBox)window.FindName("Mode");
                mode.SelectedItem = ScanMode.Quick;
                var button = (System.Windows.Controls.Button)window.FindName("StartButton");
                var jobs = (System.Windows.Controls.DataGrid)window.FindName("Jobs");
                button.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                var frame = new System.Windows.Threading.DispatcherFrame();
                var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
                var watch = System.Diagnostics.Stopwatch.StartNew();
                timer.Tick += (_, _) => { if ((button.IsEnabled && jobs.Items.Count == 1) || watch.Elapsed.TotalSeconds > 8) frame.Continue = false; };
                timer.Start();
                System.Windows.Threading.Dispatcher.PushFrame(frame);
                timer.Stop();
                Assert.Single(jobs.Items.Cast<JobInfo>());
                Assert.Equal("Completed", Assert.Single(service.Jobs()).State);
                window.Close();
            }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "The scanner window did not finish the desktop test.");
        Assert.Null(error);
    }
    [Fact]
    public void RestorePriorCatalogSchemaThenRunScanner()
    {
        var path = vault.Backup();
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                DROP TABLE ui_preferences;
                DROP TABLE archive_passwords;
                DROP TABLE archive_settings;
                DROP TABLE archive_hashes;
                DROP TABLE archive_entries;
                DROP TABLE archive_sets;
                DROP TABLE recovery_events;
                DROP TABLE recovery_batches;
                DROP TABLE recovery_rules;
                DROP TRIGGER recovery_new;
                DROP TRIGGER recovery_choice;
                DROP TABLE recovery_versions;
                DROP TRIGGER invalidate_on_scan;
                DROP TRIGGER invalidate_new_root;
                DROP TRIGGER invalidate_root;
                DROP TRIGGER invalidate_removed_root;
                DROP TRIGGER invalidate_catalog;
                DROP TRIGGER invalidate_removed_catalog;
                DROP TABLE match_results;
                DROP TABLE match_files;
                DROP TABLE match_runs;
                DROP TABLE scan_events;
                DROP TABLE file_hashes;
                DROP TABLE scan_files;
                DROP TABLE scan_heads;
                DROP TABLE scan_jobs;
                DROP INDEX ix_entries_size;
                PRAGMA user_version=2;
                """;
            cmd.ExecuteNonQuery();
        }
        using var plan = vault.PreviewRestore(path);
        plan.Apply();
        Assert.Empty(service.Jobs());
        Assert.Equal("Completed", Run().State);
    }

    public void Dispose() => Directory.Delete(temp, true);
}
