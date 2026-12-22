using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace MusicVault;

public partial class MainWindow
{
    readonly DispatcherTimer metrics = new() { Interval = TimeSpan.FromSeconds(2) };
    int refresh;
    string page = "Dashboard";
    long dbSize;
    TimeSpan previousCpu;
    long lastTime;
    void SetupWorkspace()
    {
        TextSize.ItemsSource = new[] { 12d, 13d, 14d, 15d, 16d, 18d };
        ReadDisplay();
        metrics.Tick += (_, _) => MeasureUsage();
        Loaded += (_, _) => { RefreshView(); ShowPage("Dashboard"); MeasureUsage(); metrics.Start(); };
        Closed += (_, _) => { metrics.Stop(); refresh++; };
        Closing += (_, _) =>
        {
            LayoutSettings.SidebarHidden = Sidebar.Visibility == Visibility.Collapsed;
            LayoutSettings.Panes["Catalog"] = CatalogWidth.Width.Value;
            LayoutSettings.Panes["Root"] = RootHeight.Height.Value;
        };
        PreviewKeyDown += (_, e) =>
        {
            if (busy || Keyboard.Modifiers != ModifierKeys.Control)
                return;
            if (e.Key == Key.B)
            {
                Collapse(this, e);
                e.Handled = true;
            }
            if (e.Key == Key.D)
            {
                ShowPage("Dashboard");
                e.Handled = true;
            }
            if (e.Key == Key.F && model.HasProfile)
            {
                OpenMatches(this, e);
                e.Handled = true;
            }
        };
    }
    void ReadDisplay()
    {
        binding = true;
        TextSize.SelectedItem = LayoutSettings.Font;
        Compact.IsChecked = LayoutSettings.Compact;
        Sidebar.Visibility = LayoutSettings.SidebarHidden && model.HasProfile ? Visibility.Collapsed : Visibility.Visible;
        Manage.IsExpanded = !model.HasProfile;
        CatalogWidth.Width = new(Math.Clamp(LayoutSettings.Panes.GetValueOrDefault("Catalog", 225), 118, 450));
        RootHeight.Height = new(Math.Clamp(LayoutSettings.Panes.GetValueOrDefault("Root", 130), 70, 300));
        binding = false;
    }
    void ChangeDisplay(object sender, RoutedEventArgs args)
    {
        if (binding || TextSize.SelectedItem is not double size)
            return;
        LayoutSettings.Font = size;
        LayoutSettings.Compact = Compact.IsChecked == true;
        LayoutSettings.Apply(this);
    }
    void MeasureUsage()
    {
        using var process = Process.GetCurrentProcess();
        var now = Stopwatch.GetTimestamp();
        var cpu = process.TotalProcessorTime;
        var usage = lastTime == 0 ? "" : $"CPU {Math.Clamp((cpu - previousCpu).TotalSeconds / Stopwatch.GetElapsedTime(lastTime, now).TotalSeconds / Environment.ProcessorCount, 0, 1):P0}   ·   ";
        previousCpu = cpu;
        lastTime = now;
        ResourcesLabel.Text = $"{usage}RAM {process.WorkingSet64 / 1048576d:N0} MiB   ·   DB {dbSize / 1048576d:N1} MiB   ·   M8";
    }

    async void UpdateOverview()
    {
        int revision = ++refresh;
        var id = model.Active?.Id;
        var vault = model.Database;
        var metricsText = new[] { Metric0, Metric1, Metric2, Metric3, Metric4, Metric5, Metric6, Metric7, Metric8 };
        foreach (var label in metricsText)
            label.Text = "—";
        Freshness.Text = id == null ? "Create a profile in the sidebar to begin." : "Reading saved results…";
        Ratio.Text = "No matching snapshot";
        LastScope.Text = "";
        Recent.ItemsSource = null;
        Completeness.Value = 0;
        try
        {
            var stats = await Task.Run(() =>
            {
                var results = id is long p ? vault.Matches(p).Totals() : null;
                var jobs = id is long j ? vault.Scans(j).Jobs().Take(5).ToList() : [];
                return (results, jobs, rows: id is long k ? vault.ReferenceCount(k) : 0, size: vault.DatabaseBytes());
            });
            if (revision != refresh || id != model.Active?.Id)
                return;
            dbSize = stats.size;
            if (id == null)
                return;
            var t = stats.results;
            var counts = new long?[] { stats.rows, t?.Required, t?.Verified, t?.Missing, t?.Mismatched, t?.Correctable, t?.Recoverable, t?.Unresolved, t?.Extras };
            for (int n = 0; n < counts.Length; n++)
            {
                metricsText[n].Text = counts[n]?.ToString("N0") ?? "—";
                if (metricsText[n].Parent is StackPanel { Parent: Button b } stack)
                    System.Windows.Automation.AutomationProperties.SetName(b, ((TextBlock)stack.Children[0]).Text + " " + metricsText[n].Text);
            }
            Freshness.Text = t == null ? "Add folders, import your catalog, scan the collection, then run matching." : $"Matching snapshot   {t.Created} UTC   ·   {t.Unmapped:N0} unmapped rows";
            Ratio.Text = t?.Completeness ?? "Run matching to calculate completeness";
            Completeness.Value = t is { Required: > 0 } ? 100.0 * t.Verified / t.Required : 0;
            Recent.ItemsSource = stats.jobs;
            if (stats.jobs.FirstOrDefault() is { } last)
                LastScope.Text = $"Latest scope   {last.Root}   {last.Options.Relative}   {last.Options.CatalogScope}   ·   {last.Skipped:N0} skipped   ·   {last.Errors:N0} errors";
            else
                LastScope.Text = "No saved scans for this profile.";
        }
        catch (Exception ex) { if (revision == refresh) Freshness.Text = ex.Message; }
    }
    void ReloadOverview(object sender, RoutedEventArgs e) => UpdateOverview();

    void ShowPage(string name)
    {
        page = name;
        Overview.Visibility = name == "Dashboard" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanel.Visibility = name == "Settings" ? Visibility.Visible : Visibility.Collapsed;
        CatalogPanel.Visibility = name == "Catalogs" ? Visibility.Visible : Visibility.Collapsed;
        foreach (var b in Navigation.Children.OfType<Button>())
        {
            bool selected = b.Tag?.ToString() == name;
            b.SetResourceReference(BackgroundProperty, selected ? "Accent" : "Sidebar");
            b.SetResourceReference(ForegroundProperty, selected ? "CanvasBrush" : "Ink");
            b.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        }
        if (name == "Dashboard")
            UpdateOverview();
    }
    void Navigate(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name })
            return;
        switch (name)
        {
            case "Catalogs":
            case "Dashboard":
            case "Settings":
                ShowPage(name);
                break;
            case "Explorer":
                Explore(null, false);
                break;
            case "Scan":
                OpenScanner(sender, e);
                break;
            case "History":
                Explore(MatchFilter.All, true);
                break;
            default:
                if (Enum.TryParse<MatchFilter>(name, out var filter))
                    Explore(filter, false);
                break;
        }
    }
    void Explore(MatchFilter? filter, bool history)
    {
        if (!model.HasProfile || busy)
            return;
        try
        {
            new MatchWindow(model.Matcher, model.Title, model.Light, filter, history) { Owner = this }.ShowDialog();
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        UpdateOverview();
    }
    void CheckDrop(object sender, DragEventArgs e)
    {
        e.Effects = !busy && model.HasProfile && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }
    void DropRoot(object sender, DragEventArgs e)
    {
        if (busy || !model.HasProfile || e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: 1 } paths)
            return;
        e.Handled = true;
        var menu = new ContextMenu();
        var id = model.Active?.Id;
        foreach (var kind in Enum.GetValues<RootKind>())
        {
            var item = new MenuItem { Header = $"Add {kind} folder", ToolTip = paths[0] };
            item.Click += async (_, _) =>
            {
                if (busy || id != model.Active?.Id)
                    return;
                await Run(() =>
                {
                    if (!Directory.Exists(paths[0]))
                        throw new IOException("Drop one accessible directory.");
                    model.Add(kind, paths[0]);
                });
                ShowPage("Catalogs");
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }
}
