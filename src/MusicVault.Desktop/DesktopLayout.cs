using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Input;

namespace MusicVault;

public record GridColumn(int Order, double Width, bool Star, bool Visible);
public record Placement(int X, int Y, int Width, int Height, bool Maximized);
public sealed class DesktopLayout
{
    public double Font { get; set; } = 13;
    public bool Compact { get; set; } = true;
    public bool SidebarHidden
    {
        get; set;
    }
    public Dictionary<string, Placement> Bounds { get; set; } = [];
    public Dictionary<string, double> Panes { get; set; } = [];
    public Dictionary<string, GridColumn[]> Grids { get; set; } = [];

    [StructLayout(LayoutKind.Sequential)]
    struct Box
    {
        public int Left, Top, Right, Bottom;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Monitor
    {
        public int Length; public Box Screen, Work; public int Flags;
    }
    [DllImport("user32.dll")] static extern IntPtr MonitorFromRect(ref Box box, int flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfoW(IntPtr display, ref Monitor monitor);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out Box box);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, int flags);

    public static Placement Clamp(Placement p, int x, int y, int w, int h)
    {
        int width = Math.Clamp(p.Width, Math.Min(640, w), w);
        int height = Math.Clamp(p.Height, Math.Min(460, h), h);
        return new(Math.Clamp(p.X, x, x + w - width), Math.Clamp(p.Y, y, y + h - height), width, height, p.Maximized);
    }

    static IEnumerable<FrameworkElement> Elements(FrameworkElement root)
    {
        yield return root;
        if (root is ItemsControl or TextBox or PasswordBox)
            yield break;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<FrameworkElement>())
            foreach (var control in Elements(child))
                yield return control;
    }
    static void Contrast(Window w)
    {
        foreach (var name in new[] { "CanvasBrush", "Panel", "Sidebar", "Line", "Ink", "Muted", "Accent", "Verified", "Missing", "Correction", "Duplicate", "Extra", "Issue" })
        {
            if (!SystemParameters.HighContrast)
                w.Resources.Remove(name);
            else
                w.Resources[name] = name is "CanvasBrush" or "Panel" or "Sidebar" ? SystemColors.WindowBrush : SystemColors.WindowTextBrush;
        }
    }

    public void Apply(Window window)
    {
        window.FontSize = Math.Clamp(Font, 12, 18);
        foreach (var grid in Elements(window).OfType<DataGrid>())
            grid.RowHeight = Math.Max(window.FontSize + 12, Compact ? 28 : 38);
    }

    public static void Attach(Window w)
    {
        w.UseLayoutRounding = true;
        w.SourceInitialized += (_, _) =>
        {
            Window main = w;
            while (main.Owner != null)
                main = main.Owner;
            var layout = (main as MainWindow)?.LayoutSettings ?? new DesktopLayout();
            layout.Initialize(w);
        };
    }

    void Initialize(Window w)
    {
        var key = w.GetType().Name;
        Apply(w);
        Contrast(w);
        void Update(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SystemParameters.HighContrast))
                w.Dispatcher.InvokeAsync(() => Contrast(w));
        }
        SystemParameters.StaticPropertyChanged += Update;
        var controls = Elements(w).ToArray();
        foreach (var e in controls)
        {
            if (e is TextBox or PasswordBox or ComboBox or DataGrid or GridSplitter or ListBox or TreeView)
            {
                if (AutomationProperties.GetName(e) is null or "")
                {
                    var name = e.Name == "" ? e is GridSplitter ? "Resize panes" : "Options" : Regex.Replace(e.Name, "(?<!^)[A-Z]", " $0");
                    AutomationProperties.SetName(e, name);
                }
            }
            if (e is TextBlock && e.Name is "Status" or "Progress" or "Notice")
                AutomationProperties.SetLiveSetting(e, System.Windows.Automation.AutomationLiveSetting.Polite);
            if (e is DataGrid grid)
                SetupGrid(w, grid, key + "." + grid.Name);
        }
        var hwnd = new WindowInteropHelper(w).Handle;
        GetWindowRect(hwnd, out var original);
        var initial = new Placement(original.Left, original.Top, original.Right - original.Left, original.Bottom - original.Top, false);
        var last = Bounds.GetValueOrDefault(key) ?? initial;
        var box = new Box { Left = last.X, Top = last.Y, Right = last.X + last.Width, Bottom = last.Y + last.Height };
        var monitor = new Monitor { Length = Marshal.SizeOf<Monitor>() };
        if (GetMonitorInfoW(MonitorFromRect(ref box, 2), ref monitor))
        {
            var area = monitor.Work;
            var target = Clamp(last, area.Left, area.Top, area.Right - area.Left, area.Bottom - area.Top);
            var minWidth = w.MinWidth;
            var minHeight = w.MinHeight;
            w.MinWidth = 480;
            w.MinHeight = 360;
            if (w.Content is FrameworkElement body)
            {
                // Keep virtualized grids finitely sized, even on compact, high-DPI displays.
                w.Content = null;
                var panel = new Grid();
                void FitText()
                {
                    var factor = Math.Max(1, w.FontSize / 13);
                    panel.MinWidth = (minWidth - 16) * factor;
                    panel.MinHeight = (minHeight - 40) * factor;
                }
                FitText();
                w.SizeChanged += (_, _) => FitText();
                w.LayoutUpdated += (_, _) => { if (panel.Tag is not double size || size != w.FontSize) { panel.Tag = w.FontSize; FitText(); } };
                panel.Children.Add(body);
                var scroll = new ScrollViewer
                {
                    Content = panel,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Focusable = false
                };
                w.Content = scroll;
                scroll.SetResourceReference(Control.BackgroundProperty, "CanvasBrush");
                scroll.ScrollChanged += (_, e) =>
                {
                    if (e.OriginalSource != scroll || e.ViewportWidth < 1 || e.ViewportHeight < 1)
                        return;
                    panel.Width = Math.Max(panel.MinWidth, e.ViewportWidth);
                    panel.Height = Math.Max(panel.MinHeight, e.ViewportHeight);
                };
                panel.Width = Math.Max(panel.MinWidth, w.Width - 16);
                panel.Height = Math.Max(panel.MinHeight, w.Height - 40);
            }
            if (Bounds.ContainsKey(key) || target.Width < initial.Width || target.Height < initial.Height)
            {
                w.WindowStartupLocation = WindowStartupLocation.Manual;
                SetWindowPos(hwnd, IntPtr.Zero, target.X, target.Y, target.Width, target.Height, 0x14);
            }
            if (target.Maximized)
                w.WindowState = WindowState.Maximized;
        }
        void Capture()
        {
            if (w.WindowState == WindowState.Normal && GetWindowRect(hwnd, out var r) && r.Right > r.Left)
                last = new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, false);
        }
        w.LocationChanged += (_, _) => Capture();
        w.SizeChanged += (_, _) => Capture();
        w.ContentRendered += (_, _) => Capture();
        w.Closing += (_, _) =>
        {
            Capture();
            Bounds[key] = last with
            {
                Maximized = w.WindowState == WindowState.Maximized
            };
            foreach (var grid in controls.OfType<DataGrid>())
                Grids[key + "." + grid.Name] = grid.Columns.Select(c => new GridColumn(c.DisplayIndex, c.Width.IsStar ? c.Width.Value : c.ActualWidth,
                    c.Width.IsStar, c.Visibility == Visibility.Visible)).ToArray();
        };
        w.Closed += (_, _) => SystemParameters.StaticPropertyChanged -= Update;
        w.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.F || Keyboard.Modifiers != ModifierKeys.Control)
                return;
            if (w.FindName("Query") is TextBox search)
            {
                search.Focus();
                search.SelectAll();
                e.Handled = true;
            }
        };
    }
    void SetupGrid(Window w, DataGrid grid, string key)
    {
        if (Grids.TryGetValue(key, out var saved) && saved.Length == grid.Columns.Count && saved.All(c => c != null) && saved.Any(c => c.Visible))
        {
            foreach (var (c, n) in saved.Select((c, n) => (c, n)).OrderBy(p => p.c.Order))
            {
                var column = grid.Columns[n];
                if (c.Order >= 0 && c.Order < saved.Length)
                    column.DisplayIndex = c.Order;
                if (c.Width > 0)
                    column.Width = new DataGridLength(Math.Clamp(c.Width, c.Star ? .1 : 45, 3000), c.Star ? DataGridLengthUnitType.Star : DataGridLengthUnitType.Pixel);
                column.Visibility = c.Visible ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        var menu = grid.ContextMenu = new ContextMenu();
        var columns = new MenuItem { Header = "_Columns" };
        foreach (var column in grid.Columns)
        {
            if (column.Header is string header)
                column.MinWidth = Math.Max(column.MinWidth, Math.Min(190, header.Length * 7 + 28));
            if (column is DataGridTextColumn text)
            {
                var cellText = new Style(typeof(TextBlock), text.ElementStyle);
                cellText.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
                cellText.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
                text.ElementStyle = cellText;
            }
            var item = new MenuItem { Header = column.Header?.ToString(), IsCheckable = true, IsChecked = column.Visibility == Visibility.Visible, StaysOpenOnClick = true };
            item.Click += (_, _) =>
            {
                if (!item.IsChecked && grid.Columns.Count(x => x.Visibility == Visibility.Visible) == 1)
                    item.IsChecked = true;
                column.Visibility = item.IsChecked ? Visibility.Visible : Visibility.Collapsed;
            };
            columns.Items.Add(item);
        }
        menu.Items.Add(columns);
        void Copy(string label, params string[] properties)
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) =>
            {
                var lines = grid.SelectedItems.Cast<object>().Select(row => properties.Select(p => row.GetType().GetProperty(p)?.GetValue(row)?.ToString())
                    .FirstOrDefault(s => !string.IsNullOrEmpty(s))).Where(s => s != null);
                string text = string.Join(Environment.NewLine, lines);
                if (text == "")
                    return;
                try
                {
                    Clipboard.SetText(text);
                }
                catch (COMException) { MessageBox.Show(w, "The clipboard is busy. Try again."); }
            };
            menu.Items.Add(item);
        }
        Copy("Copy _path", "Destination", "Path", "Target", "Root", "Source", "Filename");
        Copy("Copy _checksums", "Digests", "ActualHashes", "Checksum", "Crc");
        grid.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject origin && ItemsControl.ContainerFromElement(grid, origin) is DataGridRow row && !row.IsSelected)
                grid.SelectedItem = row.Item;
        };
        var style = new Style(typeof(DataGridCell), grid.CellStyle);
        style.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding("Content.Text") { RelativeSource = RelativeSource.Self }));
        var focus = new Trigger { Property = UIElement.IsKeyboardFocusWithinProperty, Value = true };
        focus.Setters.Add(new Setter(Control.BorderBrushProperty, new DynamicResourceExtension(SystemColors.HighlightTextBrushKey)));
        focus.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(2)));
        var selected = new Trigger { Property = DataGridCell.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension(SystemColors.HighlightBrushKey)));
        selected.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension(SystemColors.HighlightTextBrushKey)));
        style.Triggers.Add(selected);
        style.Triggers.Add(focus);
        grid.CellStyle = style;
    }
}
