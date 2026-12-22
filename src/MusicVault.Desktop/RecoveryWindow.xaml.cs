using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace MusicVault;

public partial class RecoveryWindow : Window
{
    readonly Vault.RecoveryService service;
    readonly MatchFilter filter;
    readonly string query;
    readonly MatchService.Selection? snapshot;
    readonly long[] selected;
    readonly MatchOptions options;
    RecoveryPreview? preview;
    RecoveryHistory? undo;
    List<EmptyFolder>? folders;
    CancellationTokenSource? active;
    public bool Changed
    {
        get; private set;
    }

    public RecoveryWindow(MatchWindow owner, Vault.RecoveryService service, MatchFilter filter, string query, MatchRow? row, MatchOptions options, MatchService.Selection? snapshot = null, long[]? selected = null)
    {
        Owner = owner;
        Resources.MergedDictionaries.Add(owner.Resources);
        InitializeComponent();
        DesktopLayout.Attach(this);
        this.service = service;
        this.filter = filter;
        this.query = query;
        this.snapshot = snapshot;
        this.selected = selected ?? (row == null ? [] : [row.Id]);
        this.options = options;
        Scope.Text = $"{filter}   ·   {(query == "" ? "All results" : query)}   ·   Selected   {row?.Destination ?? "None"}";
        if (snapshot != null)
        {
            Scope.Text = $"{snapshot.Label}  ·  {this.selected.Length} selected  ·  {snapshot.View.Description}";
            Scope.ToolTip = Scope.Text;
            SelectedButton.Content = $"Preview selected ({this.selected.Length:N0})";
            FilteredButton.Content = $"Preview all matching ({snapshot.Count:N0})";
            SelectedButton.IsEnabled = this.selected.Length > 0;
            FilteredButton.IsEnabled = snapshot.Count > 0;
        }
        Actions.ItemsSource = filter == MatchFilter.Extras ? new[] { RecoveryAction.Quarantine } :
            Enum.GetValues<RecoveryAction>().Where(a => a != RecoveryAction.Quarantine).ToArray();
        Actions.SelectedIndex = 0;
        var rules = service.Settings();
        Fill.ItemsSource = service.Roots.Where(x => x.Kind == RootKind.Fills).Select(x => x.Path);
        Collection.ItemsSource = service.Roots.Where(x => x.Kind == RootKind.Collection).Select(x => x.Path);
        Automatic.IsChecked = rules.Enabled;
        Fill.SelectedItem = rules.Fill;
        Collection.SelectedItem = rules.Collection;
        Extra.Text = rules.Extras;
        Days.Text = rules.RetainDays.ToString();
        Loaded += async (_, _) => await LoadHistory();
        Closed += (_, _) => historyRequest++;
        Notice.Text = "Preview reads files and stores a plan. It leaves your collection unchanged.";
        Closing += (_, e) => { if (active != null) { active.Cancel(); e.Cancel = true; } };
    }
    int historyRequest;
    async Task LoadHistory()
    {
        int revision = ++historyRequest;
        string queryText = HistoryQuery.Text.Trim();
        try
        {
            var batches = await Task.Run(() => service.History().Where(x => queryText == "" ||
                x.ToString().Contains(queryText, StringComparison.OrdinalIgnoreCase) ||
                x.Detail.Contains(queryText, StringComparison.OrdinalIgnoreCase)).ToList());
            if (revision != historyRequest)
                return;
            var previous = undo?.Id;
            History.ItemsSource = batches;
            if (previous is { } id)
                History.SelectedItem = batches.FirstOrDefault(h => h.Id == id);
            else
                History.SelectedIndex = 0;
            if (previous != null && History.SelectedItem == null)
                Clear();
        }
        catch (Exception error) { if (revision == historyRequest) Notice.Text = "Could not read history. " + error.Message; }
    }
    void HistoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (active == null && undo != null)
            Clear();
    }
    async void FilterHistory(object sender, RoutedEventArgs e)
    {
        Clear();
        await LoadHistory();
    }
    void Clear()
    {
        preview = null;
        undo = null;
        folders = null;
        Apply.IsEnabled = false;
        Rows.ItemsSource = null;
        Details.Text = Summary.Text = "";
    }
    void Reset(object sender, SelectionChangedEventArgs e) => Clear();
    void Stop(object sender, RoutedEventArgs e) => active?.Cancel();
    async Task WorkOn(Func<CancellationToken, Task> operation)
    {
        if (active != null)
            return;
        using var source = active = new();
        Work.IsEnabled = false;
        Cancel.IsEnabled = true;
        Notice.Text = "Checking files…";
        try
        {
            historyRequest++;
            await operation(source.Token);
            await LoadHistory();
        }
        catch (OperationCanceledException) { Notice.Text = "Cancelled. Check history before retrying."; }
        catch (Exception e) { Notice.Text = e.Message; }
        finally { active = null; Cancel.IsEnabled = false; Work.IsEnabled = true; }
    }
    void Browse(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog();
        if (picker.ShowDialog(this) == true)
            Extra.Text = picker.FolderName;
    }
    bool Approved(string message) => MessageBox.Show(this, message, "MusicVault · Confirm", MessageBoxButton.YesNo,
        MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    async void Save(object sender, RoutedEventArgs e)
    {
        bool auto = Automatic.IsChecked == true;
        if (auto && !Approved("Enable automatic missing-file copies after Run matching for the selected folders?"))
            return;
        Clear();
        await WorkOn(async token =>
        {
            if (auto && (Fill.SelectedItem == null || Collection.SelectedItem == null))
                throw new IOException("Choose both folders.");
            var rules = new RecoveryRules(auto ? (string)Fill.SelectedItem : "", auto ? (string)Collection.SelectedItem : "", Extra.Text.Trim(), int.Parse(Days.Text));
            await Task.Run(() => service.Configure(rules), token);
            Notice.Text = "Profile settings saved. Retention controls review dates only. Nothing is purged.";
        });
    }
    async void Selected(object sender, RoutedEventArgs e) => await Plan(selected);
    async void Filtered(object sender, RoutedEventArgs e) => await Plan(null);
    async Task Plan(long[]? ids)
    {
        Clear();
        var action = (RecoveryAction)Actions.SelectedItem;
        await WorkOn(async token =>
        {
            if (MatchView.Physical(filter) && filter != MatchFilter.Extras || Changed)
                throw new IOException("Return to matching and select a current destination or the Extras filter.");
            IProgress<int> progress = new Progress<int>(n => { if (active?.Token == token) Notice.Text = $"Reviewing {n:N0} of {ids?.Length ?? snapshot?.Count ?? 0:N0}…"; });
            preview = await Task.Run(() => service.Preview(ids ?? snapshot?.Ids(token) ?? service.Filtered(filter, query, token), action, token,
                snapshot: snapshot?.Version, progress: n => { if (n == 1 || n % 100 == 0) progress.Report(n); }), token);
            Rows.ItemsSource = preview.Items;
            Rows.SelectedIndex = 0;
            Summary.Text = preview.Summary;
            Apply.IsEnabled = true;
            Notice.Text = action == RecoveryAction.HardLink ? "Hard links share mutable file content. Editing one changes every linked path." :
                preview.Items.Any(i => i.ArchiveId != 0) ? "Archive entries are extracted as copies. Source archives are preserved." : "Review each destination. Originals remain in recovery storage until you decide otherwise.";
        });
    }
    void ShowRow(object sender, SelectionChangedEventArgs e)
    {
        if (Rows.SelectedItem is RecoveryItem i)
            Details.Text = $"{i.Description}   {i.Source}\nDestination   {i.Target}\nExpected   {i.Expected}\nRoot   {i.To.Path}\n{i.Digests} · SHA256 {i.Original.Sha256}\nBackup if occupied   {i.Backup}\n" +
              (i.Moves && !i.NativeMove ? $"Retained source   {i.Park}\n" : "") + string.Join("\n", preview?.Skipped ?? []);
    }
    async void Defer(object sender, RoutedEventArgs e)
    {
        if (preview != null && Rows.SelectedItem is RecoveryItem item)
            await Plan(preview.Items.Where(i => i != item).Select(i => i.Entry).ToArray());
        else if (folders != null && Rows.SelectedIndex >= 0)
        {
            folders.RemoveAt(Rows.SelectedIndex);
            ShowFolders();
        }
    }
    void ShowFolders()
    {
        Rows.ItemsSource = folders!.Select(x => new { Description = "Remove empty", Source = x.Path, Target = "", Bytes = 0, Backup = "" }).ToList();
        Summary.Text = $"{folders!.Count} empty folders · no undo";
        Apply.IsEnabled = folders.Count > 0;
    }
    async void Empty(object sender, RoutedEventArgs e)
    {
        Clear();
        await WorkOn(async token =>
        {
            folders = await Task.Run(() => service.EmptyFolders(token), token);
            ShowFolders();
            Notice.Text = "Only folders still empty at confirmation can be removed.";
        });
    }
    async void Inspect(object sender, RoutedEventArgs e)
    {
        if (History.SelectedItem is not RecoveryHistory h)
            return;
        Clear();
        await WorkOn(async token =>
        {
            var report = await Task.Run(() => service.Report(h.Id), token);
            Details.Text = h.Detail + "\n" + report;
            Summary.Text = $"{h} · Review after {h.Retention} days (0 keeps indefinitely)";
            Notice.Text = "Undo requires unchanged files. Created copies go to quarantine.";
            if (h.State is "Completed" or "CopiedNotMoved")
            {
                undo = h;
                Apply.IsEnabled = true;
            }
        });
    }
    async void Retention(object sender, RoutedEventArgs e)
    {
        Clear();
        await WorkOn(async token =>
        {
            Details.Text = await Task.Run(service.RetentionPreview, token);
            Notice.Text = "Review only. Removing originals would prevent undo.";
        });
    }
    async void Confirm(object sender, RoutedEventArgs e)
    {
        var plan = preview;
        var history = undo;
        var empty = folders;
        var message = history != null ? $"Undo {history}? Quarantine published copies and restore original paths?" :
            plan == null ? $"Remove {empty?.Count} empty folders permanently?" :
            $"Apply {string.Join(", ", plan.Items.Select(i => i.Description).Distinct())}?\n{plan.Summary}\n{Notice.Text}\n" +
            (plan.Items.Any(i => i.Occupant != null) ? "Back up and replace occupied destinations or rotate the selected files?" : "");
        if (!Approved(message))
            return;
        Clear();
        await WorkOn(async token =>
        {
            if (empty != null)
            {
                await Task.Run(() => { foreach (var folder in empty) { token.ThrowIfCancellationRequested(); service.RemoveEmpty(folder); } }, token);
                Notice.Text = "Removed empty folders.";
                return;
            }
            Changed = true;
            IProgress<string> step = new Progress<string>(s => { if (active?.Token == token) Notice.Text = s; });
            var result = await Task.Run(() => history != null ? service.Undo(history.Id) : service.Apply(plan!.Id, true, true, true, token, step.Report), token);
            Notice.Text = result.State + " · " + result.Detail;
            if (result.State != "NeedsReconciliation")
            {
                try
                {
                    await Task.Run(() => service.Refresh(options, token), token);
                }
                catch (Exception e) { Notice.Text += " · Refresh required. " + e.Message; }
            }
            Summary.Text = "Return to matching to review the new report.";
        });
    }
}
