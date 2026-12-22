using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Data;

namespace MusicVault;

public partial class MatchWindow
{
    public record Views(MatchView Current, Dictionary<string, MatchView> Saved);
    readonly Dictionary<string, MatchView> views = new(StringComparer.OrdinalIgnoreCase);
    readonly List<SortKey> ordering = [];
    MatchService.Selection? selection;
    string folder = "", signature = "";
    GridLength detailsSize = new(2, GridUnitType.Star);
    bool updating;
    MatchFilter? treeMode;
    MatchFilter ModeFilter => (MatchFilter)Filter.SelectedItem;
    MatchView ReadView()
    {
        if (!long.TryParse(Minimum.Text.Trim() == "" ? "0" : Minimum.Text, out var min) ||
            !long.TryParse(Maximum.Text.Trim() == "" ? long.MaxValue.ToString() : Maximum.Text, out var max) || min < 0 || max < min)
            throw new ArgumentException("Enter a valid nonnegative byte range.");
        return new(ModeFilter, Query.Text.Trim(), folder, Physical ? "" : CatalogQuery.Text.Trim(), min,
            max == long.MaxValue ? null : max, !Physical && WithSource.IsChecked == true, ordering.ToArray(), signature);
    }

    void SetView(MatchView view)
    {
        updating = true;
        try
        {
            Filter.SelectedItem = Enum.IsDefined(view.Filter) ? view.Filter : MatchFilter.All;
            Query.Text = view.Query;
            CatalogQuery.Text = view.Catalog;
            Minimum.Text = view.Minimum == 0 ? "" : view.Minimum.ToString();
            Maximum.Text = view.Maximum?.ToString() ?? "";
            WithSource.IsChecked = view.WithSource;
            folder = view.Folder;
            signature = view.Signature;
            ordering.Clear();
            ordering.AddRange(view.Sort ?? []);
            SetSortIndicators();
            UpdateScope();
        }
        finally { updating = false; }
    }
    void UpdateScope()
    {
        WithSource.IsEnabled = CatalogQuery.IsEnabled = !Physical;
        foreach (var column in Results.Columns)
            if (Field(column) is "Catalog" or "Memberships" or "Flags" or "Candidates")
                column.CanUserSort = !Physical;
        FolderLabel.Text = signature != "" ? signature : folder == "" ? "All folders" : folder;
        FolderLabel.ToolTip = FolderLabel.Text;
    }
    async Task RestoreViews(MatchFilter? initial, CancellationToken token)
    {
        var prefs = await Task.Run(() => service.Database.Preference<Views>("explorer", service.ProfileId), token);
        if (prefs?.Saved != null)
            foreach (var pair in prefs.Saved)
                views[pair.Key] = pair.Value;
        Presets.ItemsSource = views.Keys.Order().ToArray();
        SetView(initial.HasValue ? new(initial.Value) : prefs?.Current ?? new());
    }
    void SaveViews()
    {
        if (selection == null)
            return;
        service.Database.SavePreference("explorer", new Views(selection.View, views), service.ProfileId);
    }
    async void SaveFilter(object sender, RoutedEventArgs args)
    {
        string name = Presets.Text.Trim();
        if (name.Length is 0 or > 80)
        {
            Notice.Text = "Enter a filter name of up to 80 characters.";
            return;
        }
        await Busy(async token =>
        {
            var view = ReadView();
            ResetPages();
            await LoadPage(0);
            views[name] = view;
            Presets.ItemsSource = views.Keys.Order().ToArray();
            Presets.SelectedItem = name;
            await Task.Run(SaveViews, token);
        });
    }
    async void LoadFilter(object sender, RoutedEventArgs args)
    {
        if (views.TryGetValue(Presets.Text.Trim(), out var view))
        {
            SetView(view);
            await Search();
        }
    }
    async void DeleteFilter(object sender, RoutedEventArgs args)
    {
        if (!views.Remove(Presets.Text.Trim()))
            return;
        Presets.ItemsSource = views.Keys.Order().ToArray();
        Presets.Text = "";
        await Busy(token => Task.Run(SaveViews, token));
    }
    async void ClearView(object sender, RoutedEventArgs e)
    {
        SetView(new());
        await Search();
    }
    async void ViewKind(object sender, RoutedEventArgs e)
    {
        SetView(new(Enum.Parse<MatchFilter>((string)((Button)sender).Tag)));
        await Search();
    }
    async void ClearFolder(object sender, RoutedEventArgs e)
    {
        folder = signature = "";
        treeMode = null;
        UpdateScope();
        await Search();
    }
    record Branch(string Key, bool Group);
    async Task LoadBranches(ItemsControl parent, string prefix, string after, CancellationToken token)
    {
        var filter = ModeFilter;
        bool groups = filter == MatchFilter.RepeatedFiles;
        var children = await Task.Run(() => groups ? service.DuplicateGroups(after, token) : service.Children(filter, prefix, after, token), token);
        if (after == "")
            parent.Items.Clear();
        foreach (var path in children.Take(100))
        {
            string label = groups ? path : path[prefix.Length..].TrimEnd('\\');
            var node = new TreeViewItem { Header = label, ToolTip = path, Tag = new Branch(path, groups) };
            node.SetResourceReference(ForegroundProperty, "Ink");
            if (!groups)
            {
                node.Items.Add("Loading…");
                node.Expanded += async (_, e) =>
                {
                    e.Handled = true;
                    if (node.Items.Count == 1 && node.Items[0] is string && active == null)
                        await Busy(t => LoadBranches(node, path, "", t));
                };
            }
            parent.Items.Add(node);
        }
        if (children.Count > 100)
        {
            var more = new Button { Content = "More…" };
            more.Click += async (_, _) => await Busy(async t => { await LoadBranches(parent, prefix, children[99], t); parent.Items.Remove(more); });
            parent.Items.Add(more);
        }
    }
    async void FolderChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (!ready || active != null || e.NewValue is not TreeViewItem { Tag: Branch b })
            return;
        signature = b.Group ? b.Key : "";
        folder = b.Group ? "" : b.Key;
        UpdateScope();
        await Search();
    }
    static string Field(DataGridColumn column) => column is DataGridBoundColumn { Binding: Binding binding } ?
        binding.Path.Path : column.SortMemberPath;
    void SetSortIndicators()
    {
        foreach (var column in Results.Columns)
        {
            var sort = ordering.FirstOrDefault(x => x.Column == Field(column));
            column.SortDirection = sort == null ? null : sort.Descending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        }
    }
    async void Sort(object sender, DataGridSortingEventArgs args)
    {
        args.Handled = true;
        if (!ready || active != null)
            return;
        var field = Field(args.Column);
        var previous = ordering.FirstOrDefault(x => x.Column == field);
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            ordering.Clear();
        ordering.RemoveAll(x => x.Column == field);
        if (previous?.Descending != true)
            ordering.Add(new(field, previous != null));
        await Search();
    }
    void ChooseColumns(object sender, RoutedEventArgs args)
    {
        Results.ContextMenu!.PlacementTarget = (Button)sender;
        Results.ContextMenu.IsOpen = true;
    }
    void SelectPage(object sender, RoutedEventArgs args) => Results.SelectAll();
    void Deselect(object sender, RoutedEventArgs args) => Results.UnselectAll();
    void SelectionCount()
    {
        SelectionInfo.Text = $"{Results.SelectedItems.Count:N0} selected on page · {selection?.Count ?? 0:N0} matching";
        SelectionInfo.ToolTip = selection?.Label;
    }
    void ToggleDetails(object sender, RoutedEventArgs args)
    {
        if (DetailPane.Visibility == Visibility.Visible)
        {
            detailsSize = DetailHeight.Height;
            DetailPane.Visibility = Visibility.Collapsed;
            DetailHeight.Height = new(0);
        }
        else
        {
            DetailHeight.Height = detailsSize.Value > 0 ? detailsSize : new(2, GridUnitType.Star);
            DetailPane.Visibility = Visibility.Visible;
        }
    }
}
