using System.Windows;
using System.Windows.Controls;

namespace WorkshopModManager;

public partial class TagEditor : Window
{
    private sealed record ParentChoice(string? Id, string Name);
    private sealed record PlacementChoiceRow(TagPlacement Placement, string Name);
    private readonly ProjectState state;
    private readonly string? currentId;
    public string? SavedId { get; private set; }

    // 对话框准备可选上级，保存时交给 TagCatalog 统一校验。主窗口收到确认结果后才写入项目文件。
    internal TagEditor(ProjectState state, TagChoice? current, string? parent)
    {
        InitializeComponent();
        this.state = state;
        currentId = current?.Id;
        Title = current != null ? "编辑标签" : parent != null ? "新建子标签" : "新建标签";
        TagName.Text = current?.Name ?? "";
        var tags = TagCatalog.Choices(state);
        var branch = current == null ? [] : TagCatalog.Branch(tags, current.Id);
        var parents = new[] { new ParentChoice(null, "无（一级标签）") }
            .Concat(tags.Where(tag => !branch.Contains(tag.Id))
                .Select(tag => new ParentChoice(tag.Id, tag.Label))).ToArray();
        TagParent.ItemsSource = parents;
        TagParent.SelectedItem = parents.FirstOrDefault(choice => choice.Id == (current?.Parent ?? parent)) ?? parents[0];
        Loaded += (_, _) => { TagName.Focus(); TagName.SelectAll(); };
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        try
        {
            var placement = PlacementOptions.Visibility == Visibility.Visible
                ? (PlacementChoice.SelectedItem as PlacementChoiceRow)?.Placement : null;
            SavedId = TagCatalog.Save(state, currentId, TagName.Text, (TagParent.SelectedItem as ParentChoice)?.Id, placement);
            DialogResult = true;
        }
        catch (TagPlacementRequiredException detail)
        {
            PlacementSummary.Text = $"「{detail.Label}」有 {detail.Count} 个直接归属的 Mod。添加子标签前，请选择它们的新归属。";
            var choices = new List<PlacementChoiceRow> { new(TagPlacement.KeepUnsorted, "归入该分类下的「未细分」子标签") };
            if (detail.CanAssignToChild)
                choices.Add(new(TagPlacement.AssignToChild, "全部归入此次保存的子标签"));
            PlacementChoice.ItemsSource = choices;
            PlacementChoice.SelectedIndex = 0;
            PlacementOptions.Visibility = Visibility.Visible;
            ErrorText.Text = "";
        }
        catch (ArgumentException error) { ErrorText.Text = error.Message; }
    }

    private void ClearPlacement(object sender, SelectionChangedEventArgs e)
    {
        if (PlacementOptions != null)
            PlacementOptions.Visibility = Visibility.Collapsed;
    }
}
