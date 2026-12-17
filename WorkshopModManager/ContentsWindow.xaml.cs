using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace WorkshopModManager;

public sealed record ContentRow(string Kind, string Path, string Info);
public sealed record ContentDetails(string Summary, string Folder, IReadOnlyList<ContentRow> Rows, string? LocalFile = null,
    CoverFile? Cover = null);

public partial class ContentsWindow : Window
{
    private readonly ContentDetails details;
    private readonly bool browsePackage;
    private readonly Folder root = new("", null);
    private Folder current;
    private bool updatingTree;
    private sealed class Folder(string name, Folder? parent)
    {
        public string Name { get; } = name;
        public Folder? Parent { get; } = parent;
        public Dictionary<string, Folder> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<BrowseRow> Files { get; } = [];
        public TreeViewItem? Node { get; set; }
    }

    private sealed record BrowseRow(string Path, string Kind, string Info, string FullPath, Folder? Directory = null)
    {
        public string Icon => Directory != null ? "\uE8B7" : "\uE7C3";
    }

    private readonly List<BrowseRow> all = [];

    public ContentsWindow(string title, ContentDetails details, bool canMove = false, bool browsePackage = false)
    {
        this.details = details;
        this.browsePackage = browsePackage;
        current = root;
        InitializeComponent();
        Title = title;
        ViewerHeading.Text = title;
        ViewerSubtitle.Text = browsePackage ? "VPKMOD 资源 · 只读浏览" : "工坊基线资源清单";
        Summary.Text = details.Summary;
        Metadata.IsExpanded = !browsePackage;
        MoveButton.Visibility = canMove ? Visibility.Visible : Visibility.Collapsed;
        RevealFileButton.Visibility = details.LocalFile == null ? Visibility.Collapsed : Visibility.Visible;
        OpenFolderButton.Visibility = browsePackage ? Visibility.Collapsed : Visibility.Visible;
        PackageCover.Package = details.Cover;
        PackageCover.Visibility = details.Cover == null ? Visibility.Collapsed : Visibility.Visible;
        FolderPane.Visibility = DirectoryCommands.Visibility = browsePackage ? Visibility.Visible : Visibility.Collapsed;
        Populate();
        if (browsePackage)
        {
            var node = BuildFolderNode(root);
            FolderTree.Items.Add(node);
            node.IsExpanded = true;
            node.IsSelected = true;
        }
        RefreshRows();
    }

    private void Populate()
    {
        foreach (var row in details.Rows)
        {
            var folder = root;
            var parts = browsePackage ? row.Path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries) : [];
            for (var i = 0; i + 1 < parts.Length; i++)
            {
                var part = parts[i];
                if (!folder.Children.TryGetValue(part, out var next))
                    folder.Children.Add(part, next = new(part, folder));
                folder = next;
            }
            var file = new BrowseRow(parts.Length == 0 ? row.Path : parts[^1], row.Kind, row.Info, row.Path);
            folder.Files.Add(file);
            all.Add(file);
        }
    }

    private TreeViewItem BuildFolderNode(Folder folder)
    {
        var node = new TreeViewItem
        {
            Header = folder.Parent == null ? "包根目录" : folder.Name,
            Tag = folder,
            Padding = new Thickness(2, 4, 2, 4)
        };
        folder.Node = node;
        if (folder.Children.Count > 0)
        {
            node.Items.Add(new TreeViewItem { IsEnabled = false });
            node.Expanded += ExpandFolder;
        }
        return node;
    }

    private void ExpandFolder(object sender, RoutedEventArgs e)
    {
        if (sender is not TreeViewItem { Tag: Folder folder } item || !ReferenceEquals(sender, e.OriginalSource))
            return;
        item.Expanded -= ExpandFolder;
        item.Items.Clear();
        foreach (var child in folder.Children.Values.OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase))
            item.Items.Add(BuildFolderNode(child));
    }

    private void SelectFolder(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (!updatingTree && e.NewValue is TreeViewItem { Tag: Folder folder })
            NavigateTo(folder, false);
    }

    private void NavigateTo(Folder folder, bool syncTree = true)
    {
        if (!browsePackage)
            return;
        current = folder;
        if (Filter.Text.Length > 0)
            Filter.Clear();
        if (syncTree)
        {
            updatingTree = true;
            try
            {
                var parents = new Stack<Folder>();
                for (var parent = folder.Parent; parent != null; parent = parent.Parent)
                    parents.Push(parent);
                foreach (var parent in parents)
                    if (parent.Node != null)
                        parent.Node.IsExpanded = true;
                if (folder.Node != null)
                {
                    folder.Node.IsSelected = true;
                    folder.Node.BringIntoView();
                }
            }
            finally { updatingTree = false; }
        }
        RefreshRows();
    }

    private void FilterChanged(object sender, TextChangedEventArgs e)
    {
        if (Files != null)
            RefreshRows();
    }

    private void RefreshRows()
    {
        var search = Filter.Text.Trim();
        BrowseRow[] displayed;
        if (search.Length > 0)
            displayed = all.Where(row =>
                row.FullPath.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                row.Info.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                row.Kind.Contains(search, StringComparison.OrdinalIgnoreCase))
                .Select(row => row with { Path = row.FullPath }).ToArray();
        else
            displayed = current.Children.Values.OrderBy(folder => folder.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(folder => new BrowseRow(folder.Name, "文件夹", "", LogicalPath(folder), folder))
                .Concat(current.Files.OrderBy(row => row.Path, StringComparer.CurrentCultureIgnoreCase)).ToArray();
        Files.ItemsSource = displayed;
        CurrentPath.Text = search.Length > 0 ? "全部资源 > 搜索结果" : browsePackage ? LogicalPath(current) : "基线资源";
        UpButton.IsEnabled = current.Parent != null || search.Length > 0;
        EmptyFolder.Visibility = displayed.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyFolder.Text = search.Length > 0 ? "没有匹配的资源。" : "此目录没有可显示的资源。";
        Count.Text = $"显示 {displayed.Length:N0} 项 · 包内共 {details.Rows.Count:N0} 条资源记录";
    }

    private static string LogicalPath(Folder folder)
    {
        var parts = new Stack<string>();
        for (var part = folder; part.Parent != null; part = part.Parent)
            parts.Push(part.Name);
        return parts.Count == 0 ? "包根目录" : "包根目录 / " + string.Join(" / ", parts);
    }

    private void GoUp(object sender, RoutedEventArgs e) => NavigateTo(Filter.Text.Length > 0 ? current : current.Parent ?? root);
    private void GoRoot(object sender, RoutedEventArgs e) => NavigateTo(root);

    private void OpenEntry(object sender, MouseButtonEventArgs e)
    {
        var element = e.OriginalSource as DependencyObject;
        while (element is System.Windows.Media.Visual visual && element is not DataGridRow)
            element = System.Windows.Media.VisualTreeHelper.GetParent(visual);
        if (element is DataGridRow { Item: BrowseRow { Directory: { } directory } })
            NavigateTo(directory);
    }

    // Explicitly fill the name column, including before this control is connected
    // to the presentation source (WPF's internal scroll viewer initially measures at infinity).
    private void ResizeFileColumns(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || sender is not DataGrid grid || grid.Columns.Count != 3)
            return;
        var occupied = grid.Columns[1].Width.Value + grid.Columns[2].Width.Value;
        grid.Columns[0].Width = new DataGridLength(Math.Max(80,
            e.NewSize.Width - occupied - SystemParameters.VerticalScrollBarWidth - 2));
    }

    private void OnFileKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Files.SelectedItem is BrowseRow { Directory: { } directory })
        {
            e.Handled = true;
            NavigateTo(directory);
        }
    }

    private void OnViewerKey(object sender, KeyEventArgs e)
    {
        if (browsePackage && e.Key == Key.System && e.SystemKey == Key.Up && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
        {
            e.Handled = true;
            GoUp(sender, e);
        }
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            Filter.Focus();
            Filter.SelectAll();
        }
    }

    private void OpenFolder(object sender, RoutedEventArgs e)
    {
        try { FileBrowser.OpenFolder(details.Folder); }
        catch (Exception error) { MessageBox.Show(this, error.Message, Title); }
    }

    private void RequestMove(object sender, RoutedEventArgs e) => DialogResult = true;

    private void RevealFile(object sender, RoutedEventArgs e)
    {
        if (details.LocalFile == null)
            return;
        try { FileBrowser.RevealFile(details.LocalFile); }
        catch (Exception error) { MessageBox.Show(this, error.Message, Title); }
    }
}

internal static class FileBrowser
{
    public static void RevealFile(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"找不到本地文件。\n{path}");
        var info = new ProcessStartInfo("explorer.exe")
        {
            UseShellExecute = false,
            Arguments = $"/select,\"{Path.GetFullPath(path)}\""
        };
        Process.Start(info);
    }

    public static void OpenFolder(string path)
    {
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException($"目录尚未建立或不可访问。\n{path}");
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }
}
