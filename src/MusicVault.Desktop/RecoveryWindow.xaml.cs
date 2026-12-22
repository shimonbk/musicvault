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
    readonly MatchRow? row;
    readonly MatchOptions options;
    RecoveryPreview? preview;
    RecoveryHistory? undo;
    List<EmptyFolder>? folders;
    CancellationTokenSource? active;
    public bool Changed
    {
        get; private set;
    }

    public RecoveryWindow(MatchWindow owner, Vault.RecoveryService service, MatchFilter filter, string query, MatchRow? row, MatchOptions options)
    {
        Owner = owner;
        Resources.MergedDictionaries.Add(owner.Resources);
        InitializeComponent();
        this.service = service;
        this.filter = filter;
        this.query = query;
        this.row = row;
        this.options = options;
        Scope.Text = $"{filter}   ·   {(query == "" ? "All results" : query)}   ·   Selected   {row?.Destination ?? "None"}";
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
        LoadHistory();
        Notice.Text = "Preview reads files and stores a plan. It leaves your collection unchanged.";
        Closing += (_, e) => { if (active != null) { active.Cancel(); e.Cancel = true; } };
    }
    void LoadHistory()
    {
        var batches = service.History();
        History.ItemsSource = batches;
        History.SelectedItem = batches.FirstOrDefault(x => x.State == "NeedsReconciliation") ?? batches.FirstOrDefault();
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
            await operation(source.Token);
            LoadHistory();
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
    async void Selected(object sender, RoutedEventArgs e) => await Plan(row == null ? [] : [row.Id]);
    async void Filtered(object sender, RoutedEventArgs e) => await Plan(null);
    async Task Plan(long[]? ids)
    {
        Clear();
        var action = (RecoveryAction)Actions.SelectedItem;
        await WorkOn(async token =>
        {
            if (filter == MatchFilter.RepeatedFiles || Changed)
                throw new IOException("Return to matching and select a current destination or the Extras filter.");
            preview = await Task.Run(() => service.Preview(ids ?? service.Filtered(filter, query, token), action, token), token);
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
            var result = await Task.Run(() => history != null ? service.Undo(history.Id) : service.Apply(plan!.Id, true, true, true, token), token);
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
