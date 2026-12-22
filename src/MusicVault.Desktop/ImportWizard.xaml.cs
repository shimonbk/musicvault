using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace MusicVault;

public partial class ImportWizard : Window
{
    readonly CatalogStore store;
    readonly Dictionary<string, ImportOptions> rules;
    readonly HashSet<string> found;
    readonly string[] separators = ["Auto", ",", ";", "\t", "|"];
    CancellationTokenSource? running;
    string? selected;
    ImportOptions original = new();
    public RefreshResult? Result
    {
        get; private set;
    }

    public ImportWizard(CatalogStore store, List<string> files, List<SourceInfo> sources,
        Dictionary<string, ImportOptions> rules, Dictionary<long, string> roots, bool light)
    {
        this.store = store;
        this.rules = rules;
        found = new(files, StringComparer.OrdinalIgnoreCase);
        InitializeComponent();
        DesktopLayout.Attach(this);
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/MusicVault.Desktop;component/" + (light ? "Light" : "Dark") + ".xaml", UriKind.Relative)
        });
        Separator.ItemsSource = new[] { "Auto", "Comma", "Semicolon", "Tab", "Pipe" };
        EncodingBox.ItemsSource = new[] { "Auto", "utf-8", "utf-16", "utf-16BE", "windows-1252", "windows-1255" };
        Header.ItemsSource = Enum.GetValues<HeaderMode>();
        Mode.ItemsSource = Enum.GetValues<Layout>();
        Policy.ItemsSource = new[] { "All required", "Selected edition", "Inactive alternative" };
        Scope.ItemsSource = new[] { "This CSV", "Parent folder", "Profile default" };
        var targets = roots.ToDictionary(x => x.Key, x => $"{x.Key}  ·  {x.Value}");
        targets[0] = "Auto only for a single root";
        Target.ItemsSource = targets.OrderBy(x => x.Key);
        var missing = sources.Select(x => x.Source).Where(x => !found.Contains(x)).ToList();
        Files.ItemsSource = files.Concat(missing).ToList();
        Found.Text = $"{files.Count} CSVs   ·   {missing.Count} missing";
        Loaded += (_, _) =>
        {
            if (Files.Items.Count > 0)
                Files.SelectedIndex = 0;
            else
                Message.Text = "No CSV files found in this folder.";
        };
        Closing += (_, e) => { if (running != null) { running.Cancel(); e.Cancel = true; } };
    }

    ImportOptions Current() => new(separators[Separator.SelectedIndex], (string)EncodingBox.SelectedItem,
        (HeaderMode)Header.SelectedItem, Columns.Text.Trim(), (Layout)Mode.SelectedItem,
        Target.SelectedValue is long id && id != 0 ? id : null, RulesBox.Text,
        Sensitive.IsChecked == true, Normalize.IsChecked == true, (Edition)Policy.SelectedIndex, Group.Text.Trim());

    string Key => Scope.SelectedIndex switch
    {
        1 => Path.GetDirectoryName(selected!) + "\\",
        2 => "*",
        _ => selected!
    };

    void Capture(bool explicitSave = false)
    {
        if (selected == null)
            return;
        var options = Current();
        if (!explicitSave && options == original)
            return;
        rules[Key] = options;
        original = options;
    }

    void Populate()
    {
        if (selected == null)
            return;
        var o = CatalogStore.Options(rules, selected);
        Separator.SelectedIndex = Array.IndexOf(separators, o.Delimiter);
        EncodingBox.SelectedItem = o.Encoding;
        Header.SelectedItem = o.Header;
        Columns.Text = o.Columns;
        Mode.SelectedItem = o.Layout;
        Target.SelectedValue = o.Destination ?? 0L;
        RulesBox.Text = o.Rules;
        Sensitive.IsChecked = o.CaseSensitive;
        Normalize.IsChecked = o.Normalize;
        Policy.SelectedIndex = (int)o.Edition;
        Group.Text = o.Group;
        Scope.SelectedIndex = 0;
        original = Current();
    }

    async void SelectFile(object sender, SelectionChangedEventArgs e)
    {
        Capture();
        selected = Files.SelectedItem as string;
        Populate();
        await ShowPreview();
    }

    async void Preview(object sender, RoutedEventArgs e)
    {
        Capture(true);
        Populate();
        await ShowPreview();
    }

    async void Reset(object sender, RoutedEventArgs e)
    {
        if (selected == null)
            return;
        rules.Remove(Key);
        Populate();
        await ShowPreview();
    }

    async Task ShowPreview()
    {
        Sample.ItemsSource = null;
        if (selected == null || !found.Contains(selected))
        {
            Message.Text = "Missing source. Import to mark unavailable while keeping the existing rows.";
            return;
        }
        var file = selected;
        var options = CatalogStore.Options(rules, file);
        await Run(async token =>
        {
            var preview = await Task.Run(() => store.Preview(file, options, token));
            Sample.ItemsSource = preview.Rows;
            var f = preview.Format;
            Message.Text = $"{file}   ·   {f.Encoding}   ·   {(f.Delimiter == "\t" ? "Tab" : f.Delimiter)}   ·   {f.Evidence}   ·   {f.Mapping}\n" +
                (preview.Errors.Count > 0 ? string.Join("\n", preview.Errors) :
                Manifest.Evidence(preview.Rows.First().Checksums) + "\nFirst 20 records. Settings are saved on import.");
        });
    }

    async Task Run(Func<CancellationToken, Task> action)
    {
        if (running != null)
            return;
        using var cts = running = new();
        Controls.IsEnabled = Verify.IsEnabled = Commit.IsEnabled = Force.IsEnabled = false;
        Message.Text = "Reading catalogs…";
        try
        {
            await action(cts.Token);
        }
        catch (OperationCanceledException) { Message.Text = "Cancelled. Existing catalogs retained."; }
        catch (Exception error) { Message.Text = error.Message; }
        finally
        {
            running = null;
            Controls.IsEnabled = Verify.IsEnabled = Commit.IsEnabled = Force.IsEnabled = true;
        }
    }

    async Task Refresh(bool review)
    {
        Capture();
        bool force = Force.IsChecked == true;
        await Run(async token =>
        {
            IProgress<string> progress = new Progress<string>(text =>
            {
                if (running?.Token == token)
                    Message.Text = text;
            });
            var report = await Task.Run(() => store.Refresh(token, progress.Report, rules, force, review));
            Message.Text = $"{report.Rows:N0} rows • {report.Parsed} parsed • {report.Skipped} unchanged • {report.Missing} missing • {report.Conflicts} conflicting or colliding paths across this profile. Review only, no changes saved.{report.Examples}";
            if (!review)
                Result = report;
        });
        if (Result != null)
            DialogResult = true;
    }

    async void ValidateAll(object sender, RoutedEventArgs e) => await Refresh(true);
    async void Import(object sender, RoutedEventArgs e) => await Refresh(false);
    void Cancel(object sender, RoutedEventArgs e)
    {
        if (running != null)
            running.Cancel();
        else
            Close();
    }
}
