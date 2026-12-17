using System.Windows;
using System.Windows.Controls;

namespace WorkshopModManager;

public partial class ProjectPicker : Window
{
    private record Entry(ulong Id, string Name, bool Tracked)
    {
        public string Label => $"{Name}   ·   {Id}" + (Tracked ? "   ·   已添加" : "");
    }

    private Entry[] projects;
    private readonly IReadOnlySet<ulong> tracked;
    private readonly Func<IReadOnlyList<WorkshopItem>>? readInstalled;
    private bool refreshing;
    public ulong ProjectId { get; private set; }

    public ProjectPicker(IEnumerable<WorkshopItem> items, IReadOnlySet<ulong> tracked,
        Func<IReadOnlyList<WorkshopItem>>? readInstalled = null)
    {
        this.tracked = tracked.ToHashSet();
        this.readInstalled = readInstalled;
        projects = BuildEntries(items);
        InitializeComponent();
        if (readInstalled != null)
        {
            OpenWorkshopButton.Visibility = Visibility.Visible;
            RefreshButton.Visibility = Visibility.Visible;
        }
        RefreshList();
        Loaded += async (_, _) =>
        {
            Filter.Focus();
            if (readInstalled != null)
                await RefreshInstalled();
        };
    }

    private Entry[] BuildEntries(IEnumerable<WorkshopItem> items) => items.GroupBy(item => item.Id)
        .Select(group => group.First())
        .Select(item => new Entry(item.Id, item.ReadTitle(), tracked.Contains(item.Id)))
        .OrderBy(item => item.Tracked).ThenBy(item => item.Name).ToArray();

    private void FilterChanged(object sender, TextChangedEventArgs e)
    {
        if (Listing != null)
            RefreshList();
    }

    // 名称和部分编号用于搜索。完整链接或编号也可以打开 Steam 上尚未下载的项目。
    private void RefreshList()
    {
        var term = Filter.Text.Trim();
        var hasId = SteamWorkshopLink.TryReadId(term, out var id);
        var matches = Uri.TryCreate(term, UriKind.Absolute, out _) && hasId
            ? projects.Where(item => item.Id == id).ToArray()
            : projects.Where(item => item.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                item.Id.ToString().Contains(term, StringComparison.Ordinal)).ToArray();
        Listing.ItemsSource = matches;
        if (matches.Length == 1)
            Listing.SelectedIndex = 0;
        Count.Text = refreshing ? "正在读取 Steam 本地项目…" : matches.Length > 0 ? $"{matches.Length} 个项目" :
            hasId && readInstalled != null ? "本机暂未安装匹配的项目，可在 Steam 中打开并订阅。" : "没有找到匹配的本机工坊项目。";
        UpdateButtons();
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        if (AddButton == null || OpenWorkshopButton == null || Filter == null || Listing == null)
            return;
        AddButton.IsEnabled = !refreshing && Listing.SelectedItem != null;
        OpenWorkshopButton.IsEnabled = readInstalled != null &&
            (SteamWorkshopLink.TryReadId(Filter.Text, out _) || Listing.SelectedItem is Entry);
    }

    private void OpenWorkshop(object sender, RoutedEventArgs e)
    {
        if (!SteamWorkshopLink.TryReadId(Filter.Text, out var id))
        {
            if (Listing.SelectedItem is not Entry entry)
                return;
            id = entry.Id;
        }
        try
        {
            SteamWorkshopLink.Open(id);
            Count.Text = "等待 Steam 下载完成后，点「刷新本机列表」。";
        }
        catch (Exception error) { Count.Text = $"无法打开 Steam 工坊页面。{error.Message}"; }
    }

    private async void Refresh(object sender, RoutedEventArgs e) => await RefreshInstalled();

    private async Task RefreshInstalled()
    {
        if (readInstalled == null || refreshing)
            return;
        refreshing = true;
        RefreshButton.IsEnabled = false;
        Count.Text = "正在读取 Steam 本地项目…";
        UpdateButtons();
        Entry[]? result = null;
        string? errorText = null;
        try { result = await Task.Run(() => BuildEntries(readInstalled())).ConfigureAwait(false); }
        catch (Exception error) { errorText = $"无法读取 Steam 本地项目。{error.Message}"; }
        // Steam 文件和标题在后台读取。筛选结果与按钮状态在窗口线程一起更新。
        await Dispatcher.InvokeAsync(() =>
        {
            if (result != null)
                projects = result;
            refreshing = false;
            RefreshButton.IsEnabled = true;
            RefreshList();
            if (errorText != null)
                Count.Text = errorText;
        });
    }

    private void Accept(object sender, RoutedEventArgs e)
    {
        if (!refreshing && Listing.SelectedItem is Entry entry)
        {
            ProjectId = entry.Id;
            DialogResult = true;
        }
    }
}
