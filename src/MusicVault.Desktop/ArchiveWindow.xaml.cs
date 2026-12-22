using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.IO;

namespace MusicVault;

public partial class ArchiveWindow : Window
{
    readonly Vault.ArchiveService service;
    readonly Stack<long> pages = new();
    CancellationTokenSource? active;
    long container, cursor;
    string parent = "";
    StorageRoot? Current => Root.SelectedItem as StorageRoot;
    ArchiveRow? Selected => Rows.SelectedItem as ArchiveRow;
    public ArchiveWindow(MainWindow owner, Vault.ArchiveService service, StorageRoot? selected)
    {
        this.service = service;
        Owner = owner;
        Resources.MergedDictionaries.Add(owner.Resources);
        InitializeComponent();
        DesktopLayout.Attach(this);
        Scope.ItemsSource = Enum.GetValues<PasswordScope>();
        Scope.SelectedIndex = 0;
        RefreshPasswords();
        var limits = service.Settings();
        Depth.Text = limits.Depth.ToString();
        Quota.Text = limits.Temporary.ToString();
        MaxFile.Text = limits.Entry.ToString();
        Expanded.Text = limits.Expanded.ToString();
        Count.Text = limits.Count.ToString();
        Ratio.Text = limits.Ratio.ToString();
        Seconds.Text = limits.Seconds.ToString();
        Temp.Text = limits.Temp;
        var roots = service.Roots;
        Root.ItemsSource = roots;
        Root.SelectedItem = roots.FirstOrDefault(r => r.Id == selected?.Id) ?? roots.FirstOrDefault();
        if (roots.Count == 0)
            Notice.Text = "Add a collection or fills root first.";
        Closing += (_, e) => { if (active != null) { active.Cancel(); e.Cancel = true; } };
    }
    void RefreshPasswords()
    {
        Saved.ItemsSource = service.Passwords();
        Saved.SelectedIndex = 0;
    }
    async Task Busy(Func<CancellationToken, Task> action)
    {
        if (active != null)
            return;
        using var c = active = new();
        Work.IsEnabled = false;
        Stop.IsEnabled = true;
        try
        {
            await action(c.Token);
        }
        catch (OperationCanceledException) { Notice.Text = "Cancelled. Prior index retained."; }
        catch (Exception ex) { Notice.Text = ex.Message; }
        finally { Work.IsEnabled = true; Stop.IsEnabled = false; active = null; }
    }
    void Cancel(object sender, RoutedEventArgs e) => active?.Cancel();
    async Task Page(long start = 0)
    {
        if (Current == null)
            return;
        long root = Current.Id;
        var query = Query.Text.Trim();
        var list = await Task.Run(() => service.Page(root, container, start, query, query == "" ? parent : null));
        if (start != 0 && list.Count == 0)
            return;
        if (start > cursor)
            pages.Push(cursor);
        cursor = start;
        Rows.ItemsSource = list;
        Rows.SelectedIndex = 0;
        PageNumber.Text = $"Page {pages.Count + 1} · {list.Count}";
        Notice.Text = SevenZip.Available ? "Double-click a container or nested archive to explore it. Use Match collection to preview extraction and undo." :
            "Install current 64-bit 7-Zip (26.06 or newer) under Program Files to inspect archives.";
    }
    void Reset(long id)
    {
        pages.Clear();
        container = id;
        parent = "";
        cursor = 0;
        Query.Clear();
        Details.Clear();
    }
    async void Switch(object sender, SelectionChangedEventArgs e)
    {
        Password.Clear();
        Reset(0);
        await Busy(_ => Page());
    }
    async void Back(object sender, RoutedEventArgs e)
    {
        Reset(0);
        await Busy(_ => Page());
    }
    async void Open(object sender, RoutedEventArgs e)
    {
        if (container == 0 && Selected is { } row)
        {
            Reset(row.Id);
            await Busy(_ => Page());
        }
    }
    async void Expand(object sender, MouseButtonEventArgs e)
    {
        if (container == 0)
        {
            Open(sender, e);
            return;
        }
        if (Selected is not { } row || !ArchiveGroup.Container(row.Path))
            return;
        Reset(container);
        parent = row.Key;
        await Busy(_ => Page());
    }
    async void Up(object sender, RoutedEventArgs e)
    {
        if (parent == "")
        {
            Back(sender, e);
            return;
        }
        var key = parent[..parent.LastIndexOf('/')];
        Reset(container);
        parent = key;
        await Busy(_ => Page());
    }
    async void Find(object sender, RoutedEventArgs e)
    {
        pages.Clear();
        await Busy(_ => Page());
    }
    async void Prev(object sender, RoutedEventArgs e)
    {
        if (pages.TryPop(out long start))
            await Busy(_ => Page(start));
    }
    async void Next(object sender, RoutedEventArgs e)
    {
        if (Rows.ItemsSource is List<ArchiveRow> { Count: 150 } rows)
            await Busy(_ => Page(rows[^1].Id));
    }
    void SelectRow(object sender, SelectionChangedEventArgs e)
    {
        Password.Clear();
        Details.Text = Selected is { } row ? $"{row.State}   {row.Path}\n{row.Detail}\nStored CRC is metadata only.   Content hashes   {row.Digests}" : "";
    }
    async Task Scan(bool verify, bool selected)
    {
        if (Current == null)
            return;
        if (selected && (container != 0 || Selected == null))
        {
            Notice.Text = "Select a container first.";
            return;
        }
        var id = Current.Id;
        var file = selected ? Selected!.Path : null;
        var secret = selected ? Password.Password : "";
        Password.Clear();
        await Busy(async token =>
        {
            Notice.Text = "Checking archives…";
            IProgress<string> progress = new Progress<string>(p => { if (active?.Token == token) Notice.Text = p; });
            var n = await Task.Run(() => service.Scan(id, verify, token, file, secret, progress.Report, selected), token);
            Reset(0);
            if (file != null)
                Query.Text = file;
            await Page();
            Notice.Text = $"Checked {n} containers. Review status before matching. Stored CRC alone is not verification.";
        });
    }
    async void List(object sender, RoutedEventArgs e) => await Scan(false, false);
    async void Verify(object sender, RoutedEventArgs e) => await Scan(true, false);
    async void Retry(object sender, RoutedEventArgs e) => await Scan(true, true);
    void Browse(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog();
        if (dialog.ShowDialog(this) == true)
            Temp.Text = dialog.FolderName;
    }
    async void Save(object sender, RoutedEventArgs e) => await Busy(async token =>
    {
        var limits = new ArchiveLimits(int.Parse(Depth.Text), long.Parse(Quota.Text), long.Parse(MaxFile.Text), long.Parse(Expanded.Text),
            int.Parse(Count.Text), int.Parse(Ratio.Text), int.Parse(Seconds.Text), Temp.Text.Trim());
        await Task.Run(() => service.Configure(limits), token);
        Notice.Text = "Limits saved for this profile.";
    });
    async void SavePassword(object sender, RoutedEventArgs e) => await Busy(async token =>
    {
        var scope = (PasswordScope)Scope.SelectedItem;
        var location = scope switch
        {
            PasswordScope.Global or PasswordScope.Profile => "",
            PasswordScope.Root => Current?.Path,
            PasswordScope.Folder when container == 0 => Path.GetDirectoryName(Selected?.Path),
            PasswordScope.Archive when container == 0 => Selected?.Path,
            _ => null
        };
        if (location == null)
            throw new IOException("Select a container first.");
        if (MessageBox.Show(this, $"Remember this password for {scope} {location} using Windows protection?", "MusicVault",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        var secret = Password.Password;
        Password.Clear();
        await Task.Run(() => service.Remember(scope, location, secret), token);
        RefreshPasswords();
        Notice.Text = "Password saved. Recheck the archive to try it.";
    });
    async void Forget(object sender, RoutedEventArgs e) => await Busy(async token =>
    {
        if (Saved.SelectedItem is SecretInfo item && MessageBox.Show(this, $"Forget {item}?", "MusicVault", MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
        {
            await Task.Run(() => service.Forget(item.Id), token);
            RefreshPasswords();
            Notice.Text = "Saved password removed.";
        }
    });
}
