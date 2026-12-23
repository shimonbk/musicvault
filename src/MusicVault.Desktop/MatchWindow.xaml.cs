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
    bool Physical => Filter.SelectedItem is MatchFilter f && MatchView.Physical(f);
    MatchRow? Row => Results.SelectedItem as MatchRow;

    public MatchWindow(MatchService service, string profile, bool light, MatchFilter? initial = null, bool history = false)
    {
        this.service = service;
        automatic = service.Recovery.Settings().Enabled;
        InitializeComponent();
        DesktopLayout.Attach(this);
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
            await RestoreViews(initial, token);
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
            if (history)
                _ = Dispatcher.InvokeAsync(() => Recover(this, new RoutedEventArgs()));
        });
        Closing += (_, e) => { if (active != null) { active.Cancel(); e.Cancel = true; } };
        Loaded += (_, _) =>
        {
            if (Owner is not MainWindow w)
                return;
            var panes = w.LayoutSettings.Panes;
            TreeWidth.Width = new(Math.Clamp(panes.GetValueOrDefault("Hierarchy", 190), 120, 430));
            DetailHeight.Height = new(Math.Clamp(panes.GetValueOrDefault("Details", 2), .2, 12), GridUnitType.Star);
            if (panes.GetValueOrDefault("Hidden") == 1)
                ToggleDetails(this, new());
        };
        Closing += (_, _) =>
        {
            if (Owner is not MainWindow w)
                return;
            var panes = w.LayoutSettings.Panes;
            panes["Hierarchy"] = TreeWidth.ActualWidth;
            bool hidden = DetailPane.Visibility != Visibility.Visible;
            panes["Hidden"] = hidden ? 1 : 0;
            panes["Details"] = 3 * (hidden ? detailsSize : DetailHeight.Height).Value / Math.Max(.1, FilesHeight.Height.Value);
        };
        Closed += (_, _) => { try { SaveViews(); } catch (Exception ex) { MessageBox.Show(ex.Message, "Could not save explorer settings"); } finally { selection?.Dispose(); } };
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
        catch (Exception) when (source.IsCancellationRequested) { Notice.Text = "Cancelled. Refresh to check the current report."; }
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
            if (selection == null || (selection.View with
            {
                Sort = null
            }) != (ReadView() with
            {
                Sort = null
            }))
            {
                Notice.Text = "Apply filters with Find before opening recovery.";
                return;
            }
            var ids = Results.SelectedItems.Cast<MatchRow>().Select(x => x.Id).ToArray();
            var dialog = new RecoveryWindow(this, service.Recovery, ModeFilter, Query.Text.Trim(), Row, saved ?? new(), selection, ids);
            dialog.ShowDialog();
            treeMode = null;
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
            var timer = System.Diagnostics.Stopwatch.StartNew();
            totals = await Task.Run(() => service.Run(settings, token, n =>
            {
                if (timer.ElapsedMilliseconds < 250)
                    return;
                timer.Restart();
                progress.Report(n);
            }), token);
            treeMode = null;
            saved = settings;
            try
            {
                if (await Task.Run(() => service.Recovery.Automatic(token), token) is { } result)
                {
                    MessageBox.Show(this, result.State + " · " + result.Detail, "Automatic recovery");
                    totals = await Task.Run(() => service.Recovery.Refresh(settings, token), token);
                }
            }
            catch (System.IO.IOException ex) { MessageBox.Show(this, ex.Message, "Automatic recovery"); totals = await Task.Run(service.Totals); }
            Summary();
            ResetPages();
            await LoadPage(0);
        });
    }

    void ResetPages()
    {
        selection?.Dispose();
        selection = null;
        pages.Clear();
        cursor = 0;
    }
    async Task LoadPage(long start, long? selected = null)
    {
        var filter = (MatchFilter)Filter.SelectedItem;

        var token = active!.Token;
        if (selection == null)
        {
            Results.ItemsSource = null;
            var view = ReadView();
            selection = await Task.Run(() => service.Select(view, token), token);
            if (treeMode != filter)
            {
                if (selection.Count <= 10000)
                    await LoadBranches(Folders, "", "", token);
                else
                {
                    Folders.Items.Clear();
                    var browse = new Button { Content = filter == MatchFilter.RepeatedFiles ? "Load groups…" : "Load folders…" };
                    browse.Click += async (_, _) => await Busy(t => LoadBranches(Folders, "", "", t));
                    Folders.Items.Add(browse);
                }
                treeMode = filter;
            }
        }
        var rows = await Task.Run(() => selection.Page(start, token), token);
        if (rows.Count == 0 && start > 0)
            return;
        if (start > cursor)
            pages.Push(cursor);
        cursor = start;
        Results.ItemsSource = rows;
        Results.SelectedIndex = Math.Max(0, rows.FindIndex(r => r.Id == selected));
        PageNumber.Text = $"Page {start / 150 + 1} of {Math.Max(1, (selection.Count + 149) / 150):N0}";
        SetSortIndicators();
        SelectionCount();
        if (rows.Count == 0)
            ShowText(totals?.Coverage ?? "");
    }

    async void FilterChanged(object s, SelectionChangedEventArgs e)
    {
        if (ready && !updating && active == null)
        {
            folder = signature = "";
            UpdateScope();
            await Search();
        }
    }
    async Task Search()
    {
        if (active != null)
            return;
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
            await Busy(_ => LoadPage(cursor + 150));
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

    void SelectRow(object s, SelectionChangedEventArgs e)
    {
        SelectionCount();
        Compare();
    }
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
            ResetPages();
            await LoadPage(0, row.Id);
        });
    }
    void Cancel(object s, RoutedEventArgs e) => active?.Cancel();
}
