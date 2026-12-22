using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MusicVault;

public partial class MatchWindow : Window
{
    readonly MatchService service;
    readonly Stack<long> pages = new();
    readonly Stack<Candidate?> candidatePages = new();
    readonly Stack<long> membershipPages = new();
    CancellationTokenSource? active;
    MatchTotals? totals;
    MatchOptions? saved;
    long cursor, memberCursor, memberLast;
    Candidate? candidateCursor;
    bool ready;
    bool automatic;
    bool Physical => Filter.SelectedItem is MatchFilter.Extras or MatchFilter.RepeatedFiles;
    MatchRow? Row => Results.SelectedItem as MatchRow;

    public MatchWindow(MatchService service, string profile, bool light)
    {
        this.service = service;
        automatic = service.Recovery.Settings().Enabled;
        InitializeComponent();
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/MusicVault.Desktop;component/" + (light ? "Light" : "Dark") + ".xaml", UriKind.Relative)
        });
        Heading.Text = "Collection matching   /   " + profile;
        Mode.ItemsSource = Enum.GetValues<DiscoveryMode>();
        Policy.ItemsSource = Enum.GetValues<DigestPolicy>();
        Filter.ItemsSource = Enum.GetValues<MatchFilter>();
        Filter.SelectedIndex = 0;
        Loaded += async (_, _) => await Busy(async token =>
        {
            totals = await Task.Run(service.Totals, token);
            var options = await Task.Run(service.Settings, token);
            saved = options;
            Mode.SelectedItem = options.Mode;
            Policy.SelectedItem = options.Policy;
            Algorithms.Text = options.Selected;
            Sensitive.IsChecked = options.CaseSensitive;
            Extensions.IsChecked = options.IgnoreExtension;
            Summary();
            await LoadPage(0);
            ready = true;
        });
        Closing += (_, e) => { if (active != null) { active.Cancel(); e.Cancel = true; } };
        ShowText("");
    }

    async Task Busy(Func<CancellationToken, Task> task)
    {
        if (active != null)
            return;
        using var source = active = new();
        Work.IsEnabled = RecoveryButton.IsEnabled = false;
        Stop.IsEnabled = true;
        Notice.Text = "Reading the index…";
        try
        {
            await task(source.Token);
            Notice.Text = totals == null ? "Import catalogs and complete a root scan, then run matching." :
                $"Snapshot {totals.Created} UTC   ·   {saved?.Mode} / {saved?.Policy} {saved?.Selected}   ·   Counts overlap. Changes to policy apply on the next run.";
        }
        catch (OperationCanceledException) { Notice.Text = "Cancelled. Existing report retained."; }
        catch (Exception ex) { Notice.Text = ex.Message; }
        finally { Work.IsEnabled = RecoveryButton.IsEnabled = true; Stop.IsEnabled = false; active = null; }
    }

    void Summary()
    {
        RunButton.Content = automatic ? "_Run matching + auto copy" : "_Run matching";
        Score.Text = totals?.Completeness ?? "No current report";
        Counts.Text = totals is not { } t ? "Matching compares catalog requirements with the last whole-root indexes. No file actions are executed." :
            $"{t.Raw:N0} catalog rows  ·  {t.Unmapped:N0} unmapped  ·  {t.Missing:N0} absent at destination  ·  {t.Mismatched:N0} mismatched  ·  {t.Correctable:N0} correctable  ·  {t.Recoverable:N0} recoverable from fills  ·  {t.Ambiguous:N0} ambiguous or conflicting  ·  {t.Unresolved:N0} unresolved  ·  {t.Duplicates:N0} with duplicates  ·  {t.RepeatedFiles:N0} repeated files  ·  {t.Extras:N0} possible extras";
    }

    async void Recover(object sender, RoutedEventArgs e)
    {
        if (!ready || active != null)
            return;
        try
        {
            var dialog = new RecoveryWindow(this, service.Recovery, (MatchFilter)Filter.SelectedItem, Query.Text.Trim(), Row, saved ?? new());
            dialog.ShowDialog();
            automatic = service.Recovery.Settings().Enabled;
            await Busy(async token =>
            {
                totals = await Task.Run(service.Totals, token);
                Summary();
                ResetPages();
                await LoadPage(0);
            });
        }
        catch (Exception ex) { Notice.Text = ex.Message; }
    }

    async void RunMatch(object s, RoutedEventArgs e)
    {
        if (!ready)
            return;
        var settings = new MatchOptions((DiscoveryMode)Mode.SelectedItem, (DigestPolicy)Policy.SelectedItem,
            Algorithms.Text.Trim(), Sensitive.IsChecked == true, Extensions.IsChecked == true);
        await Busy(async token =>
        {
            IProgress<long> progress = new Progress<long>(n => { if (active?.Token == token) Notice.Text = $"Compared {n:N0} destinations…"; });
            totals = await Task.Run(() => service.Run(settings, token, progress.Report), token);
            saved = settings;
            try
            {
                if (await Task.Run(() => service.Recovery.Automatic(token), token) is { } result)
                {
                    MessageBox.Show(this, result.State + " · " + result.Detail, "Automatic recovery");
                    totals = await Task.Run(() => service.Recovery.Refresh(settings, token), token);
                }
            }
            catch (System.IO.IOException ex) { MessageBox.Show(this, ex.Message, "Automatic recovery"); totals = service.Totals(); }
            Summary();
            ResetPages();
            await LoadPage(0);
        });
    }

    void ResetPages()
    {
        pages.Clear();
        cursor = 0;
    }
    async Task LoadPage(long start, long? selected = null)
    {
        var filter = (MatchFilter)Filter.SelectedItem;
        var query = Query.Text.Trim();
        var rows = await Task.Run(() => service.Page(filter, query, start));
        if (rows.Count == 0 && start > 0)
            return;
        if (start > cursor)
            pages.Push(cursor);
        cursor = start;
        Results.ItemsSource = rows;
        Results.SelectedIndex = Math.Max(0, rows.FindIndex(r => r.Id == selected));
        PageNumber.Text = $"Page {pages.Count + 1}  ·  {rows.Count} rows";
        if (rows.Count == 0)
            ShowText(totals?.Coverage ?? "");
    }

    async void FilterChanged(object s, SelectionChangedEventArgs e)
    {
        if (ready)
            await Search();
    }
    async Task Search()
    {
        ResetPages();
        await Busy(_ => LoadPage(0));
    }
    async void Find(object s, RoutedEventArgs e) => await Search();
    async void SearchKey(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            await Search();
    }
    async void Next(object s, RoutedEventArgs e)
    {
        if (Results.ItemsSource is List<MatchRow> { Count: 150 } rows)
            await Busy(_ => LoadPage(rows[^1].Id));
    }
    async void Previous(object s, RoutedEventArgs e)
    {
        if (pages.TryPop(out var start))
            await Busy(_ => LoadPage(start));
    }

    void ShowText(string text)
    {
        Sources.Visibility = Visibility.Collapsed;
        Evidence.Visibility = Visibility.Visible;
        Pick.IsEnabled = NextSource.IsEnabled = PrevSource.IsEnabled = false;
        Evidence.Text = text;
        Evidence.ScrollToHome();
    }
    void Compare()
    {
        if (Row is not { } row)
        {
            ShowText("");
            return;
        }
        if (Physical)
        {
            ShowText($"{row.Destination}\n{row.Size:N0} bytes · {row.Evidence}\n{row.Digests}\n{row.Flags}");
            return;
        }
        ShowText($"{row.Status}   ·   {row.Flags}   ·   {row.Evidence}\nExpected   {row.Destination}   ·   {row.Size:N0} bytes\n{row.Digests}\n" +
            (row.Actual == "" ? "No indexed destination file.\n" : $"Observed   {row.Actual}   ·   {row.ActualSize:N0} bytes\n{row.ActualHashes}\n") +
            (row.Preview == "" ? "No action proposed." : row.Preview));
    }

    void SelectRow(object s, SelectionChangedEventArgs e) => Compare();
    void Details(object s, RoutedEventArgs e) => Compare();
    void Coverage(object s, RoutedEventArgs e) => ShowText(totals?.Coverage ?? "No report yet.");
    async void Candidates(object s, RoutedEventArgs e)
    {
        candidatePages.Clear();
        candidateCursor = null;
        await ShowCandidates(null);
    }
    async Task ShowCandidates(Candidate? after)
    {
        if (Physical || Row is not { } row)
            return;
        await Busy(async token =>
        {
            var page = await Task.Run(() => service.Candidates(row.Id, after, 100, token), token);
            if (page.Count == 0)
            {
                ShowText("No eligible sources. Inspect the destination evidence and scan coverage.");
                return;
            }
            candidateCursor = after;
            Sources.Visibility = Visibility.Visible;
            Evidence.Visibility = Visibility.Collapsed;
            Sources.ItemsSource = page;
            Sources.SelectedIndex = Math.Max(0, page.FindIndex(x => x.File.Id == row.Choice));
            Pick.IsEnabled = row.Status != "Verified";
            NextSource.IsEnabled = candidatePages.Count * 100 + page.Count < row.Candidates;
            PrevSource.IsEnabled = candidatePages.Count > 0;
        });
    }

    bool editionView;
    async void EditionView(object s, RoutedEventArgs e)
    {
        membershipPages.Clear();
        editionView = true;
        await Members(0);
    }
    async void Memberships(object s, RoutedEventArgs e)
    {
        membershipPages.Clear();
        editionView = false;
        await Members(0);
    }
    async Task Members(long after)
    {
        var row = Row;
        if (!editionView && (Physical || row == null))
            return;
        await Busy(async token =>
        {
            memberCursor = after;
            if (editionView)
            {
                var scores = await Task.Run(() => service.Editions(after, token), token);
                ShowText("Independent exact-destination checks per CSV. Inactive alternatives do not contribute to the profile score.\n" +
                    string.Join("\n", scores.Select(x => $"{x.Verified:N0} of {x.Rows:N0} rows   ·   {x.Policy}  {x.Group}   ·   {x.Source}")));
                if (scores.Count != 0)
                    memberLast = scores[^1].Id;
                NextSource.IsEnabled = scores.Count == 100;
            }
            else
            {
                var items = await Task.Run(() => service.Memberships(row!.Id, after), token);
                ShowText(string.Join(Environment.NewLine, items.Select(i => i.Text)));
                if (items.Count != 0)
                    memberLast = items[^1].Id;
                NextSource.IsEnabled = membershipPages.Count * 100 + items.Count < row!.Memberships;
            }
            PrevSource.IsEnabled = membershipPages.Count > 0;
        });
    }

    async void MoreSources(object s, RoutedEventArgs e)
    {
        if (Sources.IsVisible && Sources.ItemsSource is List<Candidate> list)
        {
            candidatePages.Push(candidateCursor);
            await ShowCandidates(list[^1]);
        }
        else
        {
            membershipPages.Push(memberCursor);
            await Members(memberLast);
        }
    }
    async void PreviousSource(object s, RoutedEventArgs e)
    {
        if (Sources.IsVisible && candidatePages.TryPop(out var earlier))
            await ShowCandidates(earlier);
        else if (membershipPages.TryPop(out var id))
            await Members(id);
    }
    async void Choose(object s, RoutedEventArgs e)
    {
        if (Row is not { } row || Sources.SelectedItem is not Candidate candidate)
            return;
        await Busy(async token =>
        {
            await Task.Run(() => service.Choose(row.Id, candidate.File.Id), token);
            await LoadPage(cursor, row.Id);
        });
    }
    void Cancel(object s, RoutedEventArgs e) => active?.Cancel();
}
