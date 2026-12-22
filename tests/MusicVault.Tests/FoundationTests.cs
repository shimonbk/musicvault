using Microsoft.Data.Sqlite;
using System.Windows.Media;

namespace MusicVault.Tests;

[CollectionDefinition("Desktop shell", DisableParallelization = true)]
public sealed class DesktopShellCollection
{
}

[Collection("Desktop shell")]
public sealed class FoundationTests : IDisposable
{
    readonly string temp = Directory.CreateTempSubdirectory("mv-test-").FullName;
    string Database => PortableData.Prepare(temp);
    string Folder(string name) => Directory.CreateDirectory(Path.Combine(temp, name)).FullName;

    [Fact]
    public void ProfileIsolationPersistsAcrossRestart()
    {
        var root = Folder("csv");
        File.WriteAllText(Path.Combine(root, "a.csv"), "a,1,FFFFFFFF,album");
        var model = new ShellModel(new Vault(Database));
        Assert.False(model.HasProfile);
        model.Create("One", false);
        model.Add(RootKind.Catalog, root);
        model.Import(default, _ => { });
        Assert.Single(model.Rows);
        model.Create("Two", true);
        Assert.Single(model.Roots);
        Assert.Empty(model.Rows);
        File.WriteAllText(Path.Combine(root, "a.csv"), "b,2,00000001,album");
        model.Import(default, _ => { });
        model.Rename("Second");
        model.ToggleTheme();
        model = new ShellModel(new Vault(Database));
        Assert.True(model.Light);
        Assert.Equal("Second", model.Title);
        Assert.Equal("b", Assert.Single(model.Rows).Filename);
        model.Switch(model.Profiles.Single(x => x.Name == "One"));
        Assert.Equal("a", Assert.Single(model.Rows).Filename);
        Assert.Throws<SqliteException>(() => model.Create("second", false));
        Assert.Equal("One", new ShellModel(new Vault(Database)).Title);
        model.Delete();
        Assert.Equal("b", Assert.Single(model.Rows).Filename);
        model.Delete();
        Assert.False(model.HasProfile);
    }

    [Fact]
    public void MatchingTrackSurvivesImportRootRemovalAndProfileDeletion()
    {
        var root = Folder("catalog");
        var collection = Folder("music");
        var track = Path.Combine(Folder(Path.Combine("music", "Album")), "track.mp3");
        File.WriteAllText(track, "123456789");
        File.SetLastWriteTimeUtc(track, new DateTime(2013, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        File.WriteAllText(Path.Combine(root, "demo.csv"), "track.mp3,9,CBF43926,Album");
        static object Metadata(string file) => (File.GetCreationTimeUtc(file), File.GetLastWriteTimeUtc(file),
            File.GetLastAccessTimeUtc(file), File.GetAttributes(file), new FileInfo(file).Length);
        var before = Metadata(track);
        var model = new ShellModel(new Vault(Database));
        model.Create("Test", false);
        model.Add(RootKind.Collection, collection);
        Assert.Throws<InvalidOperationException>(() => model.Import(default, _ => { }));
        model.Add(RootKind.Fills, collection);
        Assert.False(model.CanImport);
        model.Add(RootKind.Catalog, root);
        model.Import(default, _ => { });
        Assert.Equal("track.mp3", Assert.Single(model.Rows).Filename);
        model.Remove();
        model.Delete();
        Assert.Equal(before, Metadata(track));
        Assert.Equal("123456789"u8.ToArray(), File.ReadAllBytes(track));
        Assert.Single(Directory.GetFiles(collection, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void WrongProfileOrRootKindCannotReadOrReplaceRows()
    {
        var vault = new Vault(Database);
        var one = vault.Create("1");
        var two = vault.Create("2");
        var root = Folder("data2");
        var catalog = vault.AddRoot(one, RootKind.Catalog, root);
        var fills = vault.AddRoot(two, RootKind.Fills, root);
        File.WriteAllText(Path.Combine(root, "a.csv"), "a,1,00000000,folder");
        var valid = new CatalogStore(vault, one, catalog);
        valid.ImportTree(default, _ => { });
        var wrong = new CatalogStore(vault, two, catalog);
        Assert.Empty(wrong.Page(0));
        Assert.Throws<InvalidOperationException>(() => wrong.ImportTree(default, _ => { }));
        Assert.Throws<InvalidOperationException>(() => new CatalogStore(vault, two, fills).ImportTree(default, _ => { }));
        vault.RemoveRoot(two, catalog);
        Assert.Single(valid.Page(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => valid.Page(0, -1));
        File.WriteAllText(Path.Combine(root, "a.csv"), "");
        Assert.Throws<InvalidDataException>(() => valid.ImportTree(default, _ => { }));
        Assert.Single(valid.Page(0));
    }

    [Fact]
    public void PrioritySurvivesRestartAndOfflineRootsAreRetained()
    {
        var model = new ShellModel(new Vault(Database));
        model.Create("Main", false);
        model.Add(RootKind.Collection, Folder("one"));
        var offline = Path.Combine(temp, "offline");
        model.Add(RootKind.Collection, offline);
        model.Prioritize();
        Assert.Equal(offline, new ShellModel(new Vault(Database)).Roots[0].Path);
        Assert.False(Directory.Exists(offline));
    }

    static object? Sql(string file, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    [Fact]
    public void PreviewMigrationBacksUpAndRestoresFromSnapshot()
    {
        Sql(Database, """
            CREATE TABLE catalog(id INTEGER PRIMARY KEY, root TEXT, source TEXT, filename TEXT, bytes INTEGER, checksum TEXT, directory TEXT);
            INSERT INTO catalog VALUES(17,'C:\Csv','demo.csv','first',5000000000,'ABCDEF01','folder');
            """);
        var vault = new Vault(Database);
        var backup = Assert.Single(Directory.GetFiles(Folder(@"Data\DbBackups"), "*.db"));
        Assert.Equal("first", Sql(backup, "SELECT filename FROM catalog"));
        var model = new ShellModel(vault);
        var row = Assert.Single(model.Rows);
        Assert.Equal(17, row.Id);
        Assert.Equal(5000000000, row.Bytes);
        var snapshot = vault.Backup();
        model.Delete();
        var restored = new ShellModel(new Vault(snapshot));
        Assert.Equal(row, Assert.Single(restored.Rows));
        Assert.Equal("Imported library", restored.Title);
    }

    [Fact]
    public void BrokenMigrationRollsBackAndFutureSchemaIsRejected()
    {
        Sql(Database, "CREATE TABLE catalog(id INTEGER); INSERT INTO catalog VALUES(7)");
        Assert.Throws<SqliteException>(() => new Vault(Database));
        Assert.Equal(7L, Sql(Database, "SELECT id FROM catalog"));
        Assert.Equal(0L, Sql(Database, "PRAGMA user_version"));
        Assert.Equal(0L, Sql(Database, "SELECT count(*) FROM sqlite_master WHERE name='profiles'"));
        Sql(Database, "PRAGMA user_version=42");
        Assert.Throws<InvalidDataException>(() => new Vault(Database));
        Assert.Equal(42L, Sql(Database, "PRAGMA user_version"));
    }

    [Fact]
    public void PortableStorageFailsClosedWithoutFallback()
    {
        var file = Path.Combine(temp, "Data");
        File.WriteAllText(file, "protected");
        Assert.Throws<IOException>(() => PortableData.Prepare(temp));
        Assert.Equal("protected", File.ReadAllText(file));
        Assert.Throws<IOException>(() => PortableData.Prepare(@"\\server\share\app"));
    }

    [Fact]
    public void WpfShellLoadsBothPalettesOnStaThread()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var model = new ShellModel(new Vault(Database));
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
                model.Create("UI", false);
                var catalog = Folder("demo");
                File.Copy(Path.Combine(AppContext.BaseDirectory, "demo_songs.csv"), Path.Combine(catalog, "demo.csv"));
                model.Add(RootKind.Catalog, catalog);
                model.Import(default, _ => { });
                foreach (var expected in new[] { "#FF111318", "#FFF2F5FA" })
                {
                    var window = new MainWindow(model) { ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
                    window.Show();
                    window.UpdateLayout();
                    Assert.Equal(expected, ((SolidColorBrush)window.Background).Color.ToString());
                    Assert.Equal("Reference catalog", window.FindResource("ShellReferencecatalog"));
                    Assert.Equal(model.Active, ((System.Windows.Controls.ComboBox)window.FindName("Profiles")).SelectedItem);
                    static double Channel(byte value) => value <= 10 ? value / 3294.6 : Math.Pow((value / 255d + .055) / 1.055, 2.4);
                    double Lightness(string key)
                    {
                        var color = ((SolidColorBrush)window.FindResource(key)).Color;
                        return .05 + .2126 * Channel(color.R) + .7152 * Channel(color.G) + .0722 * Channel(color.B);
                    }
                    foreach (var background in new[] { "Sidebar", "Panel", "CanvasBrush" })
                        foreach (var foreground in new[] { "Ink", "Muted", "Accent", "Verified", "Missing", "Correction", "Duplicate", "Extra", "Issue" })
                        {
                            var ratio = Lightness(background) / Lightness(foreground);
                            Assert.True(Math.Max(ratio, 1 / ratio) >= 4.5, $"{foreground} on {background}");
                        }
                    foreach (var page in new[] { "Reports", "Generator", "Schedules" })
                    {
                        var tools = new ToolsWindow(window, model, page) { ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
                        tools.Show();
                        tools.UpdateLayout();
                        Assert.True(((System.Windows.FrameworkElement)tools.FindName(page)).IsVisible);
                        tools.Close();
                    }
                    var archives = new ArchiveWindow(window, model.Archives, null) { ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
                    archives.Show();
                    archives.UpdateLayout();
                    Assert.Equal("5", ((System.Windows.Controls.TextBox)archives.FindName("Depth")).Text);
                    archives.Close();
                    var toggle = (System.Windows.Controls.Button)window.FindName("ThemeButton");
                    toggle.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
                    var waited = System.Diagnostics.Stopwatch.StartNew();
                    timer.Tick += (_, _) =>
                    {
                        if ((toggle.IsEnabled && ((SolidColorBrush)window.Background).Color.ToString() != expected) || waited.Elapsed.TotalSeconds > 5)
                            frame.Continue = false;
                    };
                    timer.Start();
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                    timer.Stop();
                    Assert.True(toggle.IsEnabled);
                    Assert.NotEqual(expected, ((SolidColorBrush)window.Background).Color.ToString());
                    var store = model.Store;
                    var wizard = new ImportWizard(store, store.Discover(default), store.Sources(), store.Rules(), store.Targets, model.Light)
                    {
                        ShowInTaskbar = false,
                        ShowActivated = false,
                        Opacity = 0
                    };
                    wizard.Show();
                    wizard.UpdateLayout();
                    var preview = (System.Windows.Controls.DataGrid)wizard.FindName("Sample");
                    var until = new System.Windows.Threading.DispatcherFrame();
                    var check = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
                    waited.Restart();
                    check.Tick += (_, _) => { if (preview.Items.Count > 0 || waited.Elapsed.TotalSeconds > 4) until.Continue = false; };
                    check.Start();
                    System.Windows.Threading.Dispatcher.PushFrame(until);
                    check.Stop();
                    Assert.Equal(20, preview.Items.Count);
                    wizard.Close();
                    window.Close();

                }
            }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        // The full two-theme scenario also opens the archive explorer and import wizard.
        // Keep individual UI readiness checks above independent of the outer deadlock guard.
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "The desktop shell did not finish both theme passes.");
        Assert.Null(error);
    }

    [Fact]
    public void AliasedDatabaseIsRejectedBeforeOpeningSqlite()
    {
        var track = Path.Combine(temp, "fixture.flac");
        File.WriteAllText(track, "fixture");
        var path = Database;
        Assert.True(CreateHardLink(path, track, IntPtr.Zero));
        Assert.Throws<IOException>(() => PortableData.Prepare(temp));
        Assert.Equal("fixture", File.ReadAllText(track));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern bool CreateHardLink(string link, string existing, IntPtr securityAttributes);

    [Fact]
    public void FailedPageReadClearsPreviousProfile()
    {
        var folder = Folder("catalog");
        File.WriteAllText(Path.Combine(folder, "a.csv"), "a,1,00000000,folder");
        var model = new ShellModel(new Vault(Database));
        model.Create("First", false);
        model.Add(RootKind.Catalog, folder);
        model.Create("Second", true);
        model.Import(default, _ => { });
        Assert.Single(model.Rows);
        Sql(Database, "DROP TABLE entries");
        Assert.Throws<SqliteException>(() => model.Switch(model.Profiles.Single(x => x.Name == "First")));
        Assert.Empty(model.Rows);
        Assert.False(model.CanNext);
    }

    [Fact]
    public void RestoreReplacesAllProfilesAndCanBeUndone()
    {
        var model = new ShellModel(new Vault(Database));
        model.Create("Original", false);
        var folder = Folder("source");
        File.WriteAllText(Path.Combine(folder, "file.csv"), "a,10,00000000,album");
        model.Add(RootKind.Catalog, folder);
        model.Import(default, _ => { });
        model.ToggleTheme();
        var file = model.Backup();
        var bytes = File.ReadAllBytes(file);
        model.Delete();
        model.Create("Replacement", false);
        model.ToggleTheme();
        using (var cancelled = model.PreviewRestore(file))
        {
            Assert.Equal(1, cancelled.Profiles);
            Assert.Equal(1, cancelled.Entries);
        }
        Assert.Equal("Replacement", new ShellModel(new Vault(Database)).Title);
        using var plan = model.PreviewRestore(file);
        var undo = model.Restore(plan);
        Assert.Equal("Original", model.Title);
        Assert.True(model.Light);
        Assert.Equal("a", Assert.Single(model.Rows).Filename);
        Assert.Throws<InvalidOperationException>(() => plan.Apply());
        Assert.Equal(bytes, File.ReadAllBytes(file));
        using var revert = model.PreviewRestore(undo);
        model.Restore(revert);
        Assert.False(model.Light);
        Assert.Equal("Replacement", new ShellModel(new Vault(Database)).Title);
    }

    [Fact]
    public void RestoreRejectsCorruptForeignLiveAndFutureFiles()
    {
        var vault = new Vault(Database);
        vault.Create("Original");
        Assert.Throws<InvalidDataException>(() => vault.PreviewRestore(Database));
        var file = Path.Combine(temp, "unrelated.db");
        File.WriteAllText(file, new string('X', 1024));
        Assert.Throws<SqliteException>(() => vault.PreviewRestore(file));
        File.Delete(file);
        Sql(file, "CREATE TABLE other(id INTEGER); PRAGMA user_version=1");
        Assert.Throws<InvalidDataException>(() => vault.PreviewRestore(file));
        Sql(file, "PRAGMA user_version=99");
        Assert.Throws<InvalidDataException>(() => vault.PreviewRestore(file));
        Assert.Empty(Directory.GetFiles(Folder(@"Data\Temp")));
        Assert.Equal("Original", Assert.Single(vault.Profiles()).Name);
    }

    [Fact]
    public void FailedSafetyBackupPreventsRestore()
    {
        var vault = new Vault(Database);
        vault.Create("Before");
        var file = vault.Backup();
        vault.Create("After");
        using var plan = vault.PreviewRestore(file);
        Directory.Move(vault.BackupDirectory, Path.Combine(temp, "saved"));
        File.WriteAllText(vault.BackupDirectory, "blocked");
        Assert.Throws<IOException>(() => plan.Apply());
        Assert.Equal(2, vault.Profiles().Count);
    }

    [Fact]
    public void OnlyOneSessionCanOwnPortableData()
    {
        var db = Database;
        using (PortableData.AcquireLock(db))
            Assert.Throws<IOException>(() => PortableData.AcquireLock(db));
        using var next = PortableData.AcquireLock(db);
        Assert.True(next.CanRead);
    }

    public void Dispose() => Directory.Delete(temp, recursive: true);
}
