using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace MusicVault;

public partial class ScanWindow : Window
{
    public record ReaderSettings(int Workers, string Algorithms, string Ignore, bool Hidden, ScanMode Mode, PerformanceMode Performance = PerformanceMode.Manual);
    sealed record Choice(string Label, StorageRoot[] Roots);
    readonly ScanService service;
    readonly long catalogRoot;
    readonly string catalogScope;
    readonly Stack<long> history = new();
    long cursor;
    int revision;
    ScanControl? active;
    public ScanWindow(ScanService service, List<StorageRoot> roots, StorageRoot? selected, string scope, bool light, ScanMode? initial = null)
    {
        this.service = service;
        catalogRoot = selected?.Kind == RootKind.Catalog ? selected.Id : 0;
        catalogScope = scope;
        InitializeComponent();
        DesktopLayout.Attach(this);
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/MusicVault.Desktop;component/" + (light ? "Light" : "Dark") + ".xaml", UriKind.Relative)
        });
        var storage = roots.Where(x => x.Kind != RootKind.Catalog).ToArray();
        var choices = storage.Select(r => new Choice($"{r.Kind}  ·  {r.Path}", [r])).ToList();
        foreach (var group in storage.GroupBy(x => x.Kind))
            choices.Add(new($"All {group.Key} roots", group.ToArray()));
        if (storage.Length > 0)
            choices.Add(new("Entire profile", storage));
        Scope.ItemsSource = choices;
        Scope.SelectedIndex = Math.Max(0, Array.FindIndex(storage, r => r.Id == selected?.Id));
        SelectedCatalog.IsEnabled = catalogRoot != 0;
        CatalogLabel.Text = catalogRoot == 0 ? "Select a catalog tree node before opening to limit scope." :
            (scope.Length == 0 ? selected!.Path : scope);
        Readers.ItemsSource = new[] { 1, 2, 4, 6, 8, 12 };
        Readers.SelectedItem = 2;
        Performance.ItemsSource = Enum.GetValues<PerformanceMode>();
        Performance.SelectionChanged += (_, _) => Readers.IsEnabled = Performance.SelectedItem is PerformanceMode.Manual;
        Performance.SelectedItem = PerformanceMode.Balanced;
        Available.Text = string.Join(", ", Checksums.Algorithms) + "\nVariable output examples: BLAKE2B/256, BLAKE2S/128";
        Mode.ItemsSource = Enum.GetValues<ScanMode>();
        var prefs = service.Database.Preference<ReaderSettings>("readers", service.ProfileId);
        if (prefs != null)
        {
            if (Readers.Items.Contains(prefs.Workers))
                Readers.SelectedItem = prefs.Workers;
            if (Enum.IsDefined(prefs.Performance))
                Performance.SelectedItem = prefs.Performance;
            Manual.Text = prefs.Algorithms;
            Ignore.Text = prefs.Ignore;
            HiddenItems.IsChecked = prefs.Hidden;
        }
        Mode.SelectedItem = initial ?? (prefs != null && Enum.IsDefined(prefs.Mode) ? prefs.Mode : ScanMode.Incremental);
        Closed += (_, _) =>
        {
            try
            {
                service.Database.SavePreference("readers", new ReaderSettings((int)Readers.SelectedItem, Manual.Text, Ignore.Text, HiddenItems.IsChecked == true, (ScanMode)Mode.SelectedItem, (PerformanceMode)Performance.SelectedItem), service.ProfileId);
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Scan settings"); }
        };
        if (storage.Length == 0)
        {
            StartButton.IsEnabled = false;
            Progress.Text = "Add a collection or fills root to this profile first.";
        }
        Loaded += async (_, _) => await LoadJobs();
        Closing += (_, e) =>
        {
            if (active == null)
                return;
            e.Cancel = true;
            active.Cancel();
            Progress.Text = "Cancelling. Close again when the job finishes.";
        };
    }
    void ChangeMode(object sender, SelectionChangedEventArgs e)
    {
        Hint.Text = Mode.SelectedItem switch
        {
            ScanMode.Quick => "Metadata only. No content verification.",
            ScanMode.Incremental => "Reuse matching file identity, size, creation and write time. Preserved metadata can hide edits.",
            ScanMode.SmartFills => "Hash only files with a catalog size. Other sizes are metadata only. Not suitable for checksum-only discovery.",
            ScanMode.IndexFills => "Hash all files in fills for a reusable index.",
            ScanMode.Force => "Recompute every selected digest without using the cache.",
            _ => "Read full files and compute selected digests. Catalog matching is separate."
        };
    }

    void Auto(object s, RoutedEventArgs e) => Manual.Clear();
    void Common(object s, RoutedEventArgs e) => Manual.Text = "CRC32, SHA256";
    void All(object s, RoutedEventArgs e) => Manual.Text = string.Join(", ", Checksums.Algorithms);

    async Task LoadJobs(long before = long.MaxValue)
    {
        try
        {
            var jobs = await Task.Run(() => service.Jobs(before));
            if (before != long.MaxValue && jobs.Count == 0)
                return;
            Jobs.ItemsSource = jobs;
            Jobs.SelectedIndex = 0;
            RestartButton.IsEnabled = jobs.Count > 0;
        }
        catch (Exception ex) { Progress.Text = ex.Message; }
    }
    async Task Page(long after)
    {
        var request = ++revision;
        if (Jobs.SelectedItem is not JobInfo job)
        {
            Rows.ItemsSource = null;
            return;
        }
        var events = Events.IsChecked == true;
        Checkpoint.Text = $"Scope   {job.Options.Relative} {job.Options.CatalogScope}   ·   {job.Options.Performance} • {job.Options.Workers} manual readers   ·   Checkpoint {(job.Options.Checkpoint == 0 ? "none" : job.Options.Checkpoint)}   ·   {job.Detail}";
        try
        {
            var rows = await Task.Run(() => service.Page(job.Id, after, events));
            if (request != revision)
                return;
            if (rows.Count == 0 && after > 0)
                return;
            if (after > cursor)
                history.Push(cursor);
            cursor = after;
            Rows.ItemsSource = rows;
            PageText.Text = $"Job {job.Id}  ·  page {history.Count + 1}";
        }
        catch (Exception ex) { Progress.Text = ex.Message; }
    }
    async void SelectJob(object s, SelectionChangedEventArgs e)
    {
        history.Clear();
        await Page(0);
    }
    async void ShowEvents(object s, RoutedEventArgs e)
    {
        history.Clear();
        await Page(0);
    }
    async void Next(object s, RoutedEventArgs e)
    {
        if (Rows.ItemsSource is List<IndexedFile> { Count: 250 } rows)
            await Page(rows[^1].Id);
    }
    async void Previous(object s, RoutedEventArgs e)
    {
        if (history.TryPop(out var last))
            await Page(last);
    }
    async void Older(object s, RoutedEventArgs e)
    {
        if (Jobs.ItemsSource is List<JobInfo> { Count: > 0 } jobs)
            await LoadJobs(jobs[^1].Id);
    }
    async void Recent(object s, RoutedEventArgs e) => await LoadJobs();
    async void Restart(object s, RoutedEventArgs e)
    {
        if (Jobs.SelectedItem is not JobInfo job)
            return;
        try
        {
            await Run([job.Options with { Checkpoint = job.Id }]);
        }
        catch (Exception ex) { Progress.Text = ex.Message; }
    }
    async void Start(object sender, RoutedEventArgs e)
    {
        if (Scope.SelectedItem is not Choice choice || active != null)
            return;
        var mode = (ScanMode)Mode.SelectedItem;
        var node = SelectedCatalog.IsChecked == true ? catalogRoot : 0;
        var manual = Manual.Text.ToUpperInvariant().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (choice.Roots.Length > 1 && Subpath.Text.Length > 0)
        {
            Progress.Text = "Choose one storage root for a relative file or folder.";
            return;
        }
        var jobs = new List<ScanOptions>();
        foreach (var root in choice.Roots.OrderBy(r => r.Path.Length))
        {
            if (mode is ScanMode.SmartFills or ScanMode.IndexFills && root.Kind != RootKind.Fills)
                continue;
            if (node != 0 && root.Kind != RootKind.Collection)
                continue;
            if (jobs.Any(j => ScanFiles.IsUnder(choice.Roots.Single(x => x.Id == j.RootId).Path, root.Path)))
                continue;
            jobs.Add(new(root.Id, mode, manual, Subpath.Text.Trim(), Ignore.Text, HiddenItems.IsChecked == true,
                (int)Readers.SelectedItem, node, node == 0 ? "" : catalogScope, Performance: (PerformanceMode)Performance.SelectedItem));
        }
        if (jobs.Count == 0)
        {
            Progress.Text = "No storage roots match the selected mode and scope.";
            return;
        }
        await Run(jobs);
    }

    async Task Run(List<ScanOptions> jobs)
    {
        if (active != null)
            return;
        using var control = active = new();
        Workspace.IsEnabled = false;
        Gate.IsEnabled = Stop.IsEnabled = true;
        var watch = Stopwatch.StartNew();
        var elapsed = Stopwatch.StartNew();
        try
        {
            var roots = await Task.Run(() => service.Roots.ToDictionary(r => r.Id, r => r.Path), control.Token);
            int done = 0, incomplete = 0;
            foreach (var job in jobs)
            {
                if (control.Token.IsCancellationRequested)
                    break;
                var options = job;
                Queue.Text = $"Task {done + 1} / {jobs.Count}   ·   {job.Mode}   ·   {roots[job.RootId]}   ·   {jobs.Count - done - 1} queued";
                Queue.ToolTip = string.Join(Environment.NewLine, jobs.Skip(done).Select(j => $"{j.Mode}   {roots[j.RootId]}"));
                control.Token.ThrowIfCancellationRequested();
                if (job.Mode != ScanMode.Quick && job.Algorithms.Length == 0)
                {
                    Progress.Text = "Reading catalog requirements…";
                    var ids = await Task.Run(() => service.CatalogAlgorithms(job.CatalogRoot, job.CatalogScope, control.Token));
                    if (ids.Length == 0)
                        throw new InvalidOperationException("No confirmed checksum types in scope. Select algorithms or use Quick.");
                    options = job with
                    {
                        Algorithms = ids
                    };
                }
                watch.Restart();
                IProgress<ScanProgress> progress = new Progress<ScanProgress>(p =>
                {
                    if (active != control)
                        return;
                    Progress.Text = $"Job {p.Job}  ·  {p.State}  ·  {p.Files:N0} files  ·  {p.Hits:N0} cached digests  ·  {p.Errors:N0} errors  ·  {p.Skipped:N0} skipped  ·  {p.Bytes / 1048576.0 / Math.Max(.01, watch.Elapsed.TotalSeconds):N1} MiB/s  ·  ETA unknown  ·  {watch.Elapsed:hh\\:mm\\:ss}\n{p.Detail}";
                });
                var result = await Task.Run(() => service.Run(options, control, progress.Report));
                done++;
                if (result.State != "Completed")
                    incomplete++;
            }
            await LoadJobs();
            Progress.Text = $"{(control.Token.IsCancellationRequested ? "Cancelled. " : "")}{done} of {jobs.Count} jobs ended. {incomplete} incomplete. Select a job to inspect results and errors.";
        }
        catch (OperationCanceledException) { Progress.Text = "Cancelled."; }
        catch (Exception ex) { Progress.Text = ex.Message; }
        finally
        {
            active = null;
            Workspace.IsEnabled = true;
            Gate.IsEnabled = Stop.IsEnabled = false;
            Gate.Content = "_Pause";
            Queue.Text = $"Queue closed   ·   elapsed {elapsed.Elapsed:hh\\:mm\\:ss}";
            Queue.ToolTip = null;
        }
    }
    void Cancel(object sender, RoutedEventArgs e)
    {
        active?.Cancel();
        Progress.Text = "Cancelling…";
    }
    void Pause(object sender, RoutedEventArgs e)
    {
        if (active == null)
            return;
        if (active.Paused)
            active.Resume();
        else
            active.Pause();
        Gate.Content = active.Paused ? "_Resume" : "_Pause";
    }
}
