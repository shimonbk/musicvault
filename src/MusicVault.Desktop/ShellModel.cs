namespace MusicVault;

public sealed class ShellModel
{
    readonly Vault vault;
    public DesktopLayout Layout { get; private set; } = new();
    public void ReloadDisplay()
    {
        Layout = vault.Preference<DesktopLayout>("desktop") ?? new();
        Light = vault.Light;
    }
    public void SaveLayout() => vault.SavePreference("desktop", Layout);
    public Vault Database => vault;

    readonly Stack<long> previous = new();
    long cursor;
    public bool Light
    {
        get; private set;
    }
    public List<Profile> Profiles { get; private set; } = [];
    public Profile? Active => Profiles.SingleOrDefault(p => p.Active);
    public List<StorageRoot> Roots { get; private set; } = [];
    public StorageRoot? Selected
    {
        get; private set;
    }
    public List<CatalogRow> Rows { get; private set; } = [];
    public bool CanNext
    {
        get; private set;
    }
    public bool CanPrevious => previous.Count > 0;
    public bool CanImport => Selected?.Kind == RootKind.Catalog;
    public bool HasProfile => Active != null;
    public bool HasRoot => Selected != null;
    public string Title => Active?.Name ?? "Create your first profile";
    public string Summary => CanImport ? $"{Scope}  Page {previous.Count + 1}  ·  {Rows.Count:N0} reference rows" :
        HasRoot ? "Use Match collection for recovery. Select a catalog to import." : "Add a catalog folder to import CSV files.";
    public string ThemeLabel => Light ? "Dark theme" : "Light theme";
    long Id => Active?.Id ?? throw new InvalidOperationException("Create a profile first.");
    public Vault.ArchiveService Archives => vault.Archives(Id);
    public MatchService Matcher => vault.Matches(Id);
    public ScanService Scanner => vault.Scans(Id);
    public CatalogStore Store => CanImport ? new(vault, Id, Selected!.Id) : throw new InvalidOperationException("Select a catalog root.");

    public ShellModel(Vault vault)
    {
        this.vault = vault;
        Layout = vault.Preference<DesktopLayout>("desktop") ?? new();
        Light = vault.Light;
        Reload();
    }

    public void Reload(long? root = null)
    {
        Profiles = [];
        Roots = [];
        Choose(null);
        Profiles = vault.Profiles();
        Roots = HasProfile ? vault.Roots(Id) : [];
        Choose(Roots.FirstOrDefault(r => r.Id == root) ?? Roots.FirstOrDefault());
    }

    public List<SourceInfo> Sources { get; private set; } = [];
    public string Scope { get; private set; } = "";
    public string Totals { get; private set; } = "";
    public void Filter(string scope)
    {
        previous.Clear();
        Scope = scope;
        Page(0);
    }
    public void Forget(long id)
    {
        Store.ForgetMissing(id);
        Choose(Selected);
    }
    public void Choose(StorageRoot? root)
    {
        previous.Clear();
        Rows = [];
        CanNext = false;
        Selected = root;
        Sources = [];
        Totals = "";
        Scope = "";
        if (CanImport)
        {
            Sources = Store.Sources();
            var t = Store.Totals();
            Totals = $"Profile  ·  {t.Raw:N0} rows  ·  {t.Destinations:N0} required paths  ·  {t.Conflicts:N0} conflicts  ·  {t.Collisions:N0} spelling collisions  ·  {t.DuplicateContent:N0} repeated signatures  ·  {t.Unmapped:N0} unmapped";
        }
        Page(0);
    }

    void Page(long after)
    {
        var rows = CanImport ? Store.Page(after, 251, Scope) : [];
        CanNext = rows.Count > 250;
        Rows = rows.Take(250).ToList();
        cursor = after;
    }

    public void Next()
    {
        if (!CanNext)
            return;
        var current = cursor;
        Page(Rows[^1].Id);
        previous.Push(current);
    }

    public void Previous()
    {
        if (!CanPrevious)
            return;
        Page(previous.Peek());
        previous.Pop();
    }

    public void Switch(Profile profile)
    {
        vault.Select(profile.Id);
        Reload();
    }
    public void Create(string name, bool duplicate)
    {
        vault.Create(name, duplicate ? Id : null);
        Reload();
    }
    public void Rename(string name)
    {
        vault.Rename(Id, name);
        Reload(Selected?.Id);
    }
    public void Delete()
    {
        vault.Delete(Id);
        Reload();
    }
    public void Add(RootKind kind, string path) => Reload(vault.AddRoot(Id, kind, path));
    public void Remove()
    {
        vault.RemoveRoot(Id, Selected!.Id);
        Reload();
    }
    public void Prioritize()
    {
        vault.Prioritize(Id, Selected!.Id);
        Reload(Selected.Id);
    }
    public void ToggleTheme()
    {
        vault.Light = !Light;
        Light = !Light;
    }
    public string BackupDirectory => vault.BackupDirectory;
    public Vault.RestorePlan PreviewRestore(string file) => vault.PreviewRestore(file);
    public string Restore(Vault.RestorePlan plan)
    {
        var rollback = plan.Apply();
        Layout = vault.Preference<DesktopLayout>("desktop") ?? new();
        Light = vault.Light;
        Reload();
        return rollback;
    }
    public string Backup() => vault.Backup();
    public long Import(CancellationToken token, Action<string> progress)
    {
        try
        {
            return Store.ImportTree(token, progress);
        }
        finally { Choose(Selected); }
    }
}
