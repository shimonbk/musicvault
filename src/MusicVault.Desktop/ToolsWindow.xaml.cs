using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace MusicVault;

public partial class MainWindow
{
    void OpenTools(object sender, RoutedEventArgs e)
    {
        if (model.Active == null || busy)
            return;
        try
        {
            new ToolsWindow(this, model, (string)((Button)sender).Tag).ShowDialog();
        }
        catch (Exception error) { Status.Text = error.Message; }
        UpdateOverview();
    }
}
public partial class ToolsWindow : Window
{
    readonly Vault vault;
    readonly long profile;
    readonly string page;
    CancellationTokenSource? active;
    GenerationPreview? preview;
    GenerateOptions? approved;
    record Scope(long Id, string Label)
    {
        public override string ToString() => Label;
    }
    static Visibility Show(bool condition) => condition ? Visibility.Visible : Visibility.Collapsed;
    string Delimiter => new[] { ",", ";", "\t", "|" }[Separator.SelectedIndex];
    public ToolsWindow(MainWindow owner, ShellModel model, string page)
    {
        Owner = owner;
        Resources.MergedDictionaries.Add(owner.Resources);
        this.page = page;
        vault = model.Database;
        profile = model.Active!.Id;
        InitializeComponent();
        DesktopLayout.Attach(this);
        Heading.Text = FindResource("Tools" + page) + "   /   " + model.Title;
        bool scheduler = page == "Schedules", generator = page == "Generator";
        Reports.Visibility = Show(page == "Reports");
        Schedules.Visibility = Registered.Visibility = Manual.Visibility = Show(scheduler);
        Generator.Visibility = PreviewButton.Visibility = Show(generator);
        HashPanel.Visibility = Show(generator || scheduler);
        OutputPanel.Visibility = Show(!scheduler);
        ExecuteButton.Content = scheduler ? "Create schedule" : generator ? "Generate catalogs" : "Export report";
        ExecuteButton.IsEnabled = !generator;
        Structure.ItemsSource = Enum.GetValues<CatalogLayout>();
        Structure.SelectedIndex = 0;
        Charset.ItemsSource = new[] { "utf-8", "utf-16", "windows-1252", "windows-1255" };
        Charset.SelectedIndex = 0;
        Separator.ItemsSource = new[] { "Comma", "Semicolon", "Tab", "Pipe" };
        Separator.SelectedIndex = 0;
        CatalogRoots.ItemsSource = model.Roots.Where(r => r.Kind == RootKind.Catalog).Select(r => new Scope(r.Id, r.Path)).Prepend(new(0, "All catalog roots"));
        CatalogRoots.SelectedIndex = 0;
        Roots.ItemsSource = model.Roots.Where(r => r.Kind != RootKind.Catalog).Select(r => new Scope(r.Id, r.Kind + " • " + r.Path)).Prepend(new(0, "Entire profile"));
        Roots.SelectedIndex = 0;
        Mode.ItemsSource = Enum.GetValues<ScanMode>();
        Mode.SelectedItem = ScanMode.Incremental;
        Repeat.ItemsSource = Enum.GetValues<Frequency>();
        Repeat.SelectedItem = Frequency.Daily;
        Start.Text = DateTime.Now.AddDays(1).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        Algorithms.ToolTip = string.Join(", ", Checksums.Algorithms);
        if (scheduler)
            Algorithms.Text = "SHA256";
        Format.ItemsSource = Enum.GetValues<ReportFormat>();
        Format.SelectedIndex = 0;
        Kind.ItemsSource = Enum.GetValues<ReportKind>();
        Kind.SelectedIndex = 0;
        DetailLabel.Text = scheduler ? "Schedule and recent runs" : generator ? "Hierarchy preview" : "Report contents";
        if (generator)
            Detail.Text = @"Artist\Album.csv  •  tracks in nested disc folders share their album catalog.
Choose a source, choose a new output folder and preview before generating.";
        Notice.Text = "Ready";
        if (scheduler)
            Loaded += (_, _) => ReloadJobs();
        Closing += (_, e) => { if (active != null) { active.Cancel(); e.Cancel = true; } };
    }
    void ReportChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Kind.SelectedItem is not ReportKind kind || page != "Reports")
            return;
        bool missing = kind == ReportKind.MissingCatalogs;
        bool stats = kind is ReportKind.Catalogs or ReportKind.Artists or ReportKind.Albums;
        Format.IsEnabled = !missing;
        Empty.IsEnabled = missing;
        CatalogRoots.IsEnabled = missing || stats;
        Charset.IsEnabled = Separator.IsEnabled = !missing && Format.SelectedItem is not ReportFormat.Xlsx;
        Filter.IsEnabled = missing || kind is ReportKind.Files or ReportKind.Candidates;
        Detail.Text = kind switch
        {
            ReportKind.Files => "Destination, status, evidence, sizes, checksums, observed path, chosen source and suggested action.",
            ReportKind.Candidates => "Ranked sources, locations, checksums, proposed actions and review flags for each destination.",
            ReportKind.MissingCatalogs => "Original relative paths, file names and CSV formats. Multiple roots get separate folders.",
            ReportKind.Scans => "Scan history with scope, timing, coverage, errors and cache hits.",
            ReportKind.Errors => "Diagnostics and excluded paths by job and root.",
            ReportKind.Recovery => "Recovery batches with outcomes, timestamps, details and retention.",
            _ => "References, verified, missing, mismatched, correctable and unresolved counts per group."
        };
        if (sender == Kind)
        {
            Filter.ItemsSource = missing ? new[] { MatchFilter.Missing, MatchFilter.Unresolved } : Enum.GetValues<MatchFilter>().Where(f => kind != ReportKind.Candidates || !MatchView.Physical(f)).ToArray();
            Filter.SelectedIndex = 0;
        }
        ReportHelp.Text = missing ? "Exact machine-readable CSV. Unresolved further limits missing rows to those without a chosen source. Search matches catalog or destination." :
            (stats ? "Counts include each required catalog membership. Search by catalog path. " : "") +
            (Format.SelectedItem is ReportFormat.ExactCsv ? "Exact CSV may contain formulas. Use SpreadsheetCsv or Xlsx before opening untrusted data in a spreadsheet." : "Spreadsheet reports write potentially active values as text.");
    }
    void Browse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog();
        if (dialog.ShowDialog(this) != true)
            return;
        if ((string)((Button)sender).Tag == "Source")
            SourcePath.Text = dialog.FolderName;
        else
            Output.Text = Path.Combine(dialog.FolderName, $"MusicVault {page} {DateTime.Now:yyyyMMdd-HHmmss}");
    }
    GenerateOptions Options() => new(SourcePath.Text, Output.Text, Algorithms.Text, (CatalogLayout)Structure.SelectedItem, Header.IsChecked == true, Delimiter, Charset.Text, Slashes.IsChecked == true, Exclude.Text, Hidden.IsChecked == true);
    void Cancel(object sender, RoutedEventArgs e) => active?.Cancel();
    async Task Work(Func<CancellationToken, Action<long>, Task<string>> action)
    {
        if (active != null)
            return;
        using var cts = active = new();
        Controls.IsEnabled = false;
        Stop.IsEnabled = true;
        Notice.Text = "Working…";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long last = -250;
        IProgress<long> progress = new Progress<long>(n => { if (active == cts) Notice.Text = $"{n:N0} records • {clock.Elapsed:hh\\:mm\\:ss}"; });
        void Report(long n)
        {
            if (clock.ElapsedMilliseconds - last >= 250)
            {
                last = clock.ElapsedMilliseconds;
                progress.Report(n);
            }
        }
        try
        {
            Notice.Text = await action(cts.Token, Report);
        }
        catch (Exception) when (cts.IsCancellationRequested) { Notice.Text = "Cancelled"; }
        catch (Exception error) { Notice.Text = error.Message; }
        finally { active = null; Stop.IsEnabled = false; Controls.IsEnabled = true; }
    }
    async void Preview(object sender, RoutedEventArgs e)
    {
        ExecuteButton.IsEnabled = false;
        Detail.Clear();
        await Work(async (token, progress) =>
        {
            approved = Options();
            preview = await Task.Run(() => vault.Generate(approved, token, progress));
            Detail.Text = string.Join(Environment.NewLine, preview.Examples);
            ExecuteButton.IsEnabled = true;
            return $"{preview.Files:N0} files • {preview.Excluded:N0} excluded • {preview.Catalogs:N0} catalogs • first 100 shown";
        });
    }
    bool Confirm(string text) => MessageBox.Show(this, text, "MusicVault", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
    async void Execute(object sender, RoutedEventArgs e)
    {
        if (page == "Schedules")
        {
            await SaveJob();
            return;
        }
        await Work(async (token, progress) =>
        {
            var folder = Output.Text;
            long count;
            if (page == "Generator")
            {
                var options = Options();
                if (options != approved || preview == null)
                    throw new ArgumentException("Preview the current settings first.");
                if (!Confirm($"Generate {preview.Catalogs:N0} new catalogs for {preview.Files:N0} files in {folder}?"))
                    return "Cancelled";
                count = (await Task.Run(() => vault.Generate(options, token, progress, preview))).Files;
                ExecuteButton.IsEnabled = false;
            }
            else
            {
                var report = new ReportOptions(folder, (ReportKind)Kind.SelectedItem, (ReportFormat)Format.SelectedItem,
                    (MatchFilter)Filter.SelectedItem, Search.Text, Charset.Text, Delimiter, ((Scope)CatalogRoots.SelectedItem).Id, Empty.IsChecked == true);
                count = await Task.Run(() => vault.Export(profile, report, token, progress));
            }
            Detail.Text = folder;
            return $"Published {count:N0} records";
        });
    }

    Schedule Draft(bool manual = false)
    {
        if (!manual && string.IsNullOrWhiteSpace(JobName.Text))
            throw new ArgumentException("Enter a schedule name.");
        var when = manual ? DateTime.Now : DateTime.ParseExact(Start.Text, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        if (!manual && when <= DateTime.Now)
            throw new ArgumentException("Choose a future local start time.");
        var root = ((Scope)Roots.SelectedItem).Id;
        var mode = (ScanMode)Mode.SelectedItem;
        if (root == 0 && Relative.Text != "")
            throw new ArgumentException("Choose one root for a subfolder.");
        if (root != 0)
            ScanFiles.Resolve(@"C:\Scope", Relative.Text);
        if (mode != ScanMode.Quick && Algorithms.Text != "")
            Vault.Algorithms(Algorithms.Text);
        return new(Guid.NewGuid(), JobName.Text, root, mode, Algorithms.Text, Relative.Text, (Frequency)Repeat.SelectedItem, when, CatchUp.IsChecked == true, Wake.IsChecked == true, LoggedOff.IsChecked == true);
    }
    async void RunNow(object sender, RoutedEventArgs e) => await Work(async (token, _) =>
    {
        var job = Draft(true);
        List<string> log = [];
        int result = await Task.Run(() => job.Execute(vault, profile, log.Add, token));
        Detail.Text = string.Join(Environment.NewLine, log);
        return result == 0 ? "Scan complete" : "Scan incomplete. Review Tasks.";
    });
    void ReloadJobs(Guid? key = null)
    {
        var jobs = Schedule.For(vault, profile);
        Jobs.ItemsSource = jobs;
        Jobs.SelectedItem = jobs.FirstOrDefault(s => s.Id == key) ?? jobs.FirstOrDefault();
        if (jobs.Length == 0)
            Detail.Text = "No schedules for this profile.";
    }
    async void ShowJob(object sender, SelectionChangedEventArgs e)
    {
        if (Jobs.SelectedItem is not Schedule schedule)
            return;
        try
        {
            string text = await Task.Run(() => schedule.History(vault, profile));
            if (ReferenceEquals(Jobs.SelectedItem, schedule))
                Detail.Text = text;
        }
        catch (Exception ex) { Notice.Text = ex.Message; }
    }
    void Refresh(object sender, RoutedEventArgs e) => ReloadJobs((Jobs.SelectedItem as Schedule)?.Id);
    async Task SaveJob() => await Work(async (token, _) =>
    {
        var job = Draft();
        if (!Confirm($"Register a Windows task for {job.Name} starting {job.Start:g} on this account?"))
            return "Cancelled";
        await Task.Run(() =>
        {
            var jobs = Schedule.For(vault, profile);
            if (!vault.Scans(profile).Roots.Any(r => (job.Root == 0 || job.Root == r.Id) &&
                (job.Mode is not (ScanMode.SmartFills or ScanMode.IndexFills) || r.Kind == RootKind.Fills)))
                throw new ArgumentException("No compatible storage roots.");
            job.Register(profile, AppContext.BaseDirectory);
            try
            {
                vault.SavePreference("schedules", jobs.Append(job).ToArray(), profile);
            }
            catch { job.Remove(profile); throw; }
        }, token);
        ReloadJobs(job.Id);
        return "Schedule registered";
    });
    async void Toggle(object sender, RoutedEventArgs e) => await ChangeJob(false);
    async void Remove(object sender, RoutedEventArgs e) => await ChangeJob(true);
    async Task ChangeJob(bool remove)
    {
        if (Jobs.SelectedItem is not Schedule job || remove && !Confirm($"Remove {job.Name} from Windows Task Scheduler?"))
            return;
        await Work(async (token, _) =>
        {
            await Task.Run(() =>
            {
                var jobs = Schedule.For(vault, profile);
                if (remove)
                    job.Remove(profile);
                else
                    job.Enable(profile, !job.Enabled);
                try
                {
                    vault.SavePreference("schedules", jobs.Where(x => !remove || x.Id != job.Id).Select(x => x.Id == job.Id ? job with { Enabled = !job.Enabled } : x).ToArray(), profile);
                }
                catch { if (!remove) job.Enable(profile, job.Enabled); throw; }
            }, token);
            ReloadJobs(job.Id);
            return "Schedule updated";
        });
    }
}
