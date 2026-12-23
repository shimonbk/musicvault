using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using Microsoft.Win32;

namespace MusicVault;

public record SettingsBackup(int Version, bool Light, DesktopLayout Desktop, ScanWindow.ReaderSettings? Readers, MatchWindow.Views? Explorer)
{
    public static SettingsBackup Capture(Vault vault, long profile, DesktopLayout layout) => new(1, vault.Light, layout,
        vault.Preference<ScanWindow.ReaderSettings>("readers", profile), vault.Preference<MatchWindow.Views>("explorer", profile));

    public void Save(Vault vault, string folder)
    {
        using var stage = new Publication(folder, vault.ProtectedRoots());
        stage.Write("Settings.json", s => JsonSerializer.Serialize(s, this));
        stage.Publish(default);
    }
    public static SettingsBackup Read(string path)
    {
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose a settings JSON file.");
        using var stream = File.OpenRead(path);
        if (stream.Length > 8388608)
            throw new InvalidDataException("Settings file too large.");
        var data = JsonSerializer.Deserialize<SettingsBackup>(stream, new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true });
        static bool Invalid(MatchView v) => v == null || !Enum.IsDefined(v.Filter) || v.Minimum < 0 || v.Maximum < v.Minimum ||
            v.Sort is { Length: > 16 } || v.Sort?.Any(k => k == null) == true;
        if (data is not { Version: 1, Desktop.Font: 12 or 13 or 14 or 15 or 16 or 18 } ||
            data.Desktop.Bounds.Values.Any(p => p == null || p.Width is < 1 or > 100000 || p.Height is < 1 or > 100000) ||
            data.Desktop.Grids.Values.Any(g => g == null || g.Any(c => c == null || c.Width < 0)) ||
            data.Readers is { } r && (!Enum.IsDefined(r.Mode) || !Enum.IsDefined(r.Performance) || r.Workers is not (1 or 2 or 4 or 6 or 8 or 12)) ||
            data.Explorer is { } e && (Invalid(e.Current) || e.Saved.Values.Any(Invalid)))
            throw new InvalidDataException("Invalid or incompatible settings.");
        return data;
    }
    public void Apply(Vault vault, long profile) => vault.RestorePreferences(profile, Light, Desktop, Readers, Explorer);
}

public partial class MainWindow
{
    async void ExportSettings(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Choose a parent folder for a new settings backup" };
        if (picker.ShowDialog(this) != true || model.Active is not { } p)
            return;
        string folder = Path.Combine(picker.FolderName, $"MusicVault settings {DateTime.Now:yyyyMMdd-HHmmss}");
        LayoutSettings.SidebarHidden = !Sidebar.IsVisible;
        await Run(() => SettingsBackup.Capture(model.Database, p.Id, LayoutSettings).Save(model.Database, folder), "Settings saved to " + folder);
    }
    async void ImportSettings(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = "MusicVault settings (*.json)|*.json" };
        if (picker.ShowDialog(this) != true || model.Active is not { } p)
            return;
        SettingsBackup? settings = null;
        await Run(() => settings = SettingsBackup.Read(picker.FileName));
        if (settings == null || !Confirm($"Replace display settings and the scanner and explorer preferences for {p.Name}? A database backup will be saved first. Schedules, roots, passwords and recovery rules stay unchanged."))
            return;
        await Run(() =>
        {
            model.Database.Backup();
            settings.Apply(model.Database, p.Id);
            model.ReloadDisplay();
        }, "Settings restored. Reopen MusicVault for saved window positions.");
        ApplyTheme();
        ReadDisplay();
        LayoutSettings.Apply(this);
    }
}
