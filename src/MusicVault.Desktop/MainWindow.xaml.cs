using System.IO;
using System.Windows;
using Microsoft.Win32;
namespace MusicVault;

public partial class MainWindow : Window
{
    readonly CatalogStore store; CancellationTokenSource? cancel; readonly Stack<long> history = new(); long cursor = 0; long last = 0;
    public MainWindow()
    {
        InitializeComponent();
        store = new(Path.Combine(AppContext.BaseDirectory, "Data", "musicvault.db"));
        LoadPage();
    }
    void LoadPage()
    {
        var rows = store.Page(cursor);
        Rows.ItemsSource = rows;
        last = rows.Count > 0 ? rows[^1].Id : cursor;
        Count.Text = $"{rows.Count} rows";
    }
    void Browse(object s, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog();
        if (dialog.ShowDialog() == true)
            Root.Text = dialog.FolderName;
    }
    async void Import(object s, RoutedEventArgs e)
    {
        if (cancel != null)
            return;
        var root = Root.Text;
        if (!Directory.Exists(root))
        {
            Status.Text = "Select an existing CSV directory.";
            return;
        }
        cancel = new();
        ImportButton.IsEnabled = false;
        var token = cancel.Token;
        var progress = new Progress<string>(p => Status.Text = "Importing " + p);
        try
        {
            var n = await Task.Run(() => store.ImportTree(root, token, p => ((IProgress<string>)progress).Report(p)));
            Status.Text = $"Imported {n:N0} records.";
        }
        catch (OperationCanceledException) { Status.Text = "Cancelled. Previously committed catalogs retained."; }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { cancel.Dispose(); cancel = null; ImportButton.IsEnabled = true; history.Clear(); cursor = 0; LoadPage(); }
    }
    void Cancel(object s, RoutedEventArgs e) => cancel?.Cancel();
    void Next(object s, RoutedEventArgs e)
    {
        if (last == cursor || store.Page(last, 1).Count == 0)
            return;
        history.Push(cursor);
        cursor = last;
        LoadPage();
    }
    void Previous(object s, RoutedEventArgs e)
    {
        if (history.Count > 0)
        {
            cursor = history.Pop();
            LoadPage();
        }
    }
}
