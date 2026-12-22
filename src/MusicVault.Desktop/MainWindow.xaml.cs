using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using System.IO;

namespace MusicVault;

public partial class MainWindow : Window
{
    readonly ShellModel model;
    bool busy, binding;
    CancellationTokenSource? cancellation;

    public MainWindow(ShellModel model)
    {
        this.model = model;
        InitializeComponent();
        ApplyTheme();
        RefreshView();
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
        catch (OperationCanceledException) { Status.Text = "Cancelled. Previously committed catalogs retained."; }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally
        {
            RefreshView();
            Workspace.IsEnabled = true;
            busy = false;
        }
    }

    async void Switch(object sender, SelectionChangedEventArgs e)
    {
        if (binding || busy || Profiles.SelectedItem is not Profile profile)
            return;
        ProfileName.Clear();
        await Run(() => model.Switch(profile));
    }

    async void Choose(object sender, SelectionChangedEventArgs e)
    {
        if (binding || busy || Roots.SelectedItem is not StorageRoot root)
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
        if (Confirm($"Delete profile “{model.Title}” and its catalog records? Files on disk will be kept."))
            await Run(model.Delete);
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

    async void Import(object sender, RoutedEventArgs e)
    {
        using var source = new CancellationTokenSource();
        cancellation = source;
        Stop.IsEnabled = true;
        IProgress<string> progress = new Progress<string>(p =>
        {
            if (cancellation == source)
                Status.Text = "Importing " + p;
        });
        string message = "";
        await Run(() => message = $"Imported {model.Import(source.Token, progress.Report):N0} reference rows.");
        if (message.Length > 0)
            Status.Text = message;
        Stop.IsEnabled = false;
        cancellation = null;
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
                if (!Confirm($"Restore {file}?\n\n{plan.Profiles:N0} profiles and {plan.Entries:N0} reference rows will replace ALL current profiles, roots, catalogs and preferences.\n\nA backup of the current database will be saved first. Music files will stay untouched."))
                {
                    Status.Text = "Restore cancelled.";
                    return;
                }
                string? rollback = null;
                await Run(() => rollback = model.Restore(plan));
                if (rollback != null)
                {
                    ProfileName.Clear();
                    ApplyTheme();
                    Status.Text = "Restored. Previous database saved to " + rollback;
                }
            }
        }
        catch (Exception error) { Status.Text = error.Message; }
    }

    void Collapse(object sender, RoutedEventArgs e) =>
        Sidebar.Visibility = Sidebar.IsVisible ? Visibility.Collapsed : Visibility.Visible;
}
