using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using System.IO;

namespace MusicVault;

public partial class MainWindow : Window
{
    readonly ShellModel model;
    public DesktopLayout LayoutSettings => model.Layout;
    bool busy, binding;
    CancellationTokenSource? cancellation;

    public MainWindow(ShellModel model)
    {
        this.model = model;
        InitializeComponent();
        DesktopLayout.Attach(this);
        ApplyTheme();
        RefreshView();
        if (page == "Dashboard" && IsLoaded)
            UpdateOverview();
        SetupWorkspace();
        Closed += (_, _) => { try { model.SaveLayout(); } catch (Exception ex) { MessageBox.Show(ex.Message, "Could not save display settings"); } };
        Closing += (_, e) =>
        {
            if (!busy)
                return;
            e.Cancel = true;
            cancellation?.Cancel();
            Status.Text = "Waiting for the current operation. Close again when ready.";
        };
    }

    void ApplyTheme()
    {
        Resources.MergedDictionaries.Clear();
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/MusicVault.Desktop;component/English.xaml", UriKind.Relative)
        });
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/MusicVault.Desktop;component/" + (model.Light ? "Light" : "Dark") + ".xaml", UriKind.Relative)
        });
    }

    void RefreshView()
    {
        binding = true;
        try
        {
            DataContext = null;
            DataContext = model;
            Profiles.SelectedItem = model.Active;
            Roots.SelectedItem = model.Selected;
            if (displayed != model.Sources)
            {
                displayed = model.Sources;
                treeOffset = 0;
                RenderTree();
            }
            foreach (var root in model.Roots)
                if (root.Availability == "Unknown")
                    CheckRoot(root);
        }
        finally { binding = false; }
    }

    static async void CheckRoot(StorageRoot root)
    {
        root.Availability = "Checking…";
        root.Availability = await Task.Run(() => Directory.Exists(root.Path)) ? "Available" : "Unavailable";
    }

    async Task Run(Action work, string success = "Ready")
    {
        if (busy)
            return;
        busy = true;
        Workspace.IsEnabled = false;
        Status.Text = "Working…";
        try
        {
            await Task.Run(work);
            Status.Text = success;
        }
        catch (OperationCanceledException) { Status.Text = "Cancelled. Previously committed data retained."; }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally
        {
            RefreshView();
            if (page == "Dashboard" && IsLoaded)
                UpdateOverview();
            Workspace.IsEnabled = true;
            busy = false;
        }
    }

    async void Switch(object sender, SelectionChangedEventArgs e)
    {
        if (binding || busy || Profiles.SelectedItem is not Profile profile || profile.Id == model.Active?.Id)
            return;
        ProfileName.Clear();
        await Run(() => model.Switch(profile));
    }

    async void Choose(object sender, SelectionChangedEventArgs e)
    {
        if (binding || busy || Roots.SelectedItem is not StorageRoot root || root.Id == model.Selected?.Id)
            return;
        await Run(() => model.Choose(root));
    }

    bool Confirm(string question) => MessageBox.Show(this, question, "MusicVault", MessageBoxButton.YesNo,
        MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    async void Create(object sender, RoutedEventArgs e)
    {
        var name = ProfileName.Text;
        await Run(() => model.Create(name, false));
    }

    async void Rename(object sender, RoutedEventArgs e)
    {
        var name = ProfileName.Text;
        if (Confirm($"Rename profile “{model.Title}” to “{name}”?"))
            await Run(() => model.Rename(name));
    }

    async void Duplicate(object sender, RoutedEventArgs e)
    {
        var name = ProfileName.Text;
        if (Confirm($"Copy root settings from “{model.Title}” into “{name}”? Catalog records stay separate."))
            await Run(() => model.Create(name, true));
    }

    async void Delete(object sender, RoutedEventArgs e)
    {
        if (Confirm($"Delete profile “{model.Title}”, its catalog records and scheduled scans? Files on disk will be kept."))
            await Run(() =>
            {
                foreach (var job in Schedule.For(model.Database, model.Active!.Id))
                    job.Remove(model.Active.Id);
                model.Delete();
            });
        if (!model.HasProfile)
        {
            Sidebar.Visibility = Visibility.Visible;
            Manage.IsExpanded = true;
        }
    }

    void OpenArchives(object sender, RoutedEventArgs e)
    {
        try
        {
            new ArchiveWindow(this, model.Archives, model.Selected).ShowDialog();
            UpdateOverview();
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
    void OpenMatches(object sender, RoutedEventArgs e)
    {
        Explore(null, false);

    }
    void OpenScanner(object sender, RoutedEventArgs e)
    {
        if (busy || !model.HasProfile)
            return;
        try
        {
            var mode = sender is Button { Tag: string tag } && Enum.TryParse<ScanMode>(tag, out var m) ? m : (ScanMode?)null;
            new ScanWindow(model.Scanner, model.Roots, model.Selected, model.Scope, model.Light, mode) { Owner = this }.ShowDialog();
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        UpdateOverview();

    }
    async void Add(object sender, RoutedEventArgs e)
    {
        var kind = Enum.Parse<RootKind>((string)((Button)sender).Tag);
        var picker = new OpenFolderDialog { Title = $"Choose {kind} folder" };
        if (picker.ShowDialog(this) != true)
            return;
        var path = picker.FolderName;
        await Run(() => model.Add(kind, path));
    }

    async void Remove(object sender, RoutedEventArgs e)
    {
        if (Confirm($"Remove {model.Selected?.Path} and its imported records from this profile? Files will be kept."))
            await Run(model.Remove);
    }

    List<SourceInfo>? displayed;
    int treeOffset;

    void RenderTree()
    {
        CatalogTree.Items.Clear();
        ForgetButton.IsEnabled = false;
        var folders = new Dictionary<string, TreeViewItem>();
        var counts = new Dictionary<string, (int Files, long Rows)>();
        foreach (var item in model.Sources)
        {
            for (var parent = Path.GetDirectoryName(item.Source); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
            {
                var key = parent + "\\";
                var total = counts.GetValueOrDefault(key);
                counts[key] = (total.Files + 1, total.Rows + item.Count);
            }
        }
        foreach (var source in model.Sources.Skip(treeOffset).Take(100))
        {
            string folder = "";
            ItemsControl parent = CatalogTree;
            foreach (var part in (Path.GetDirectoryName(source.Source) ?? "").Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                folder += part + "\\";
                if (!folders.TryGetValue(folder, out var node))
                {
                    node = new TreeViewItem { Header = $"{part}  ·  {counts[folder].Files} CSVs  ·  {counts[folder].Rows:N0}", Tag = folder, IsExpanded = true };
                    folders.Add(folder, node);
                    parent.Items.Add(node);
                }
                parent = node;
            }
            var state = source.Available ? source.Policy.ToString() : "Missing";
            var label = $"{Path.GetFileNameWithoutExtension(source.Source)}  ·  {source.Count:N0}  ·  {state} {source.Note}";
            parent.Items.Add(new TreeViewItem
            {
                Header = label,
                Tag = source,
                ToolTip = $"{source.Source}\n{source.Group}   {source.Note}\nGeneration {source.Generation}\n{source.Format}"
            });
        }
        foreach (var folder in folders.Values)
            folder.SetResourceReference(ForegroundProperty, "Ink");
        TreePage.Text = $"{model.Sources.Count} catalogs  ·  page {treeOffset / 100 + 1}";
    }

    async void FilterTree(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (busy || binding || e.NewValue is not TreeViewItem node)
            return;
        ForgetButton.IsEnabled = node.Tag is SourceInfo { Available: false };
        var scope = node.Tag is SourceInfo source ? source.Source : (string)node.Tag;
        await Run(() => model.Filter(scope));
    }

    async void Forget(object sender, RoutedEventArgs e)
    {
        if (CatalogTree.SelectedItem is TreeViewItem { Tag: SourceInfo source } &&
            Confirm($"Remove reference rows for missing catalog {source.Source}? Music files are unaffected."))
            await Run(() => model.Forget(source.Id));
    }

    async void AllSources(object sender, RoutedEventArgs e)
    {
        RenderTree();
        await Run(() => model.Filter(""));
    }
    void BackTree(object sender, RoutedEventArgs e)
    {
        treeOffset = Math.Max(0, treeOffset - 100);
        RenderTree();
    }
    void MoreTree(object sender, RoutedEventArgs e)
    {
        if (treeOffset + 100 < model.Sources.Count)
        {
            treeOffset += 100;
            RenderTree();
        }
    }

    async void Import(object sender, RoutedEventArgs e)
    {
        using var source = new CancellationTokenSource();
        cancellation = source;
        Stop.IsEnabled = true;
        var store = model.Store;
        List<string>? files = null;
        Dictionary<string, ImportOptions>? rules = null;
        Dictionary<long, string>? targets = null;
        await Run(() =>
        {
            rules = store.Rules();
            targets = store.Targets;
            files = store.Discover(source.Token);
        });
        Stop.IsEnabled = false;
        cancellation = null;
        if (files == null)
            return;
        var wizard = new ImportWizard(store, files, model.Sources, rules!, targets!, model.Light) { Owner = this };
        if (wizard.ShowDialog() == true && wizard.Result is { } r)
            await Run(() => model.Choose(model.Selected),
                $"{r.Rows:N0} rows · {r.Parsed} parsed · {r.Skipped} unchanged · {r.Moved} moved · {r.Missing} missing · {r.Conflicts} paths to review");
    }
    void Cancel(object sender, RoutedEventArgs e) => cancellation?.Cancel();
    async void Next(object sender, RoutedEventArgs e) => await Run(model.Next);
    async void Previous(object sender, RoutedEventArgs e) => await Run(model.Previous);
    async void Prioritize(object sender, RoutedEventArgs e) => await Run(model.Prioritize);
    async void Theme(object sender, RoutedEventArgs e)
    {
        await Run(model.ToggleTheme);
        ApplyTheme();
    }
    async void CheckDatabase(object sender, RoutedEventArgs e)
    {
        string? folder = null;
        if (sender is Button { Tag: "Export" })
        {
            var picker = new OpenFolderDialog { Title = "Save aggregate diagnostics without paths, names or passwords" };
            if (picker.ShowDialog(this) != true)
                return;
            folder = Path.Combine(picker.FolderName, $"MusicVault health {DateTime.Now:yyyyMMdd-HHmmss}");
        }
        using var source = cancellation = new CancellationTokenSource();
        HealthLabel.Text = "Checking SQLite integrity and storage…";
        Stop.IsEnabled = true;
        string result = "";
        try
        {
            await Run(() =>
            {
                var health = model.Database.Health(source.Token);
                if (folder != null)
                    model.Database.SaveDiagnostics(folder, health, source.Token);
                result = health.Summary + (folder == null ? "" : " • Saved to " + folder);
            });
            HealthLabel.Text = result == "" ? Status.Text : result;
        }
        finally { Stop.IsEnabled = false; cancellation = null; }
    }

    async void Backup(object sender, RoutedEventArgs e)
    {
        string? target = null;
        await Run(() => target = model.Backup());
        if (target != null)
            Status.Text = "Verified backup saved to " + target;
    }
    async void Restore(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "Select a trusted MusicVault backup",
            Filter = "MusicVault backup (*.db)|*.db",
            InitialDirectory = model.BackupDirectory
        };
        if (picker.ShowDialog(this) != true)
            return;
        var file = picker.FileName;
        Vault.RestorePlan? plan = null;
        await Run(() => plan = model.PreviewRestore(file), "Backup verified");
        if (plan == null)
            return;
        try
        {
            using (plan)
            {
                if (!Confirm($"Restore {file}?\n\n{plan.Profiles:N0} profiles and {plan.Entries:N0} reference rows will replace ALL current profiles, roots, catalogs and preferences.\n\nA backup of the current database will be saved first. Existing Windows scan tasks will be removed. Recreate schedules after restore. Music files will stay untouched."))
                {
                    Status.Text = "Restore cancelled.";
                    return;
                }
                string? rollback = null;
                string warning = "";
                await Run(() =>
                {
                    var old = model.Profiles.SelectMany(p => Schedule.For(model.Database, p.Id).Select(job => (p.Id, job))).ToList();
                    rollback = model.Restore(plan);
                    foreach (var (id, job) in old)
                    {
                        try
                        {
                            job.Remove(id);
                        }
                        catch { warning += " Remove obsolete Windows task " + job.TaskName + " manually."; }
                    }
                });
                if (rollback != null)
                {
                    ProfileName.Clear();
                    ReadDisplay();
                    LayoutSettings.Apply(this);
                    ApplyTheme();
                    Status.Text = "Restored. Previous database saved to " + rollback + warning;
                }
            }
        }
        catch (Exception error) { Status.Text = error.Message; }
    }

    void Collapse(object sender, RoutedEventArgs e) =>
        Sidebar.Visibility = Sidebar.IsVisible ? Visibility.Collapsed : Visibility.Visible;
}
