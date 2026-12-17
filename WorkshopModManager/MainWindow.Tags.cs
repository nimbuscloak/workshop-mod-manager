using System.Windows;
using System.Windows.Controls;

namespace WorkshopModManager;

// 分类树负责展示和确认。层级、归属和迁移规则由 TagCatalog 维护。
public partial class MainWindow
{
    private static readonly StringComparer TagNames = StringComparer.OrdinalIgnoreCase;
    private sealed record CategoryKey(string? Tag = null, bool Untagged = false);
    private sealed record CategoryRow(CategoryKey Key, string? Parent, string Name, string Path, int Count);
    private CategoryKey category = new();
    private CategoryRow[] categoryRows = [];
    private ulong categoryProject;
    private bool tagsEditable;

    private void RenderTags(ProjectState state, ulong project, TagChoice[] choices, ModTagIndex tagIndex)
    {
        CategoryRow[] rows =
        [
            new(new(), null, "全部 Mod", "全部 Mod", tagIndex.Keys.Count),
            new(new(Untagged: true), null, "未归类", "未归类", tagIndex.UntaggedCount),
            .. choices.Select(tag => new CategoryRow(new(tag.Id), tag.Parent, tag.Name, tag.Label, tagIndex.Count(tag.Id)))
        ];
        if (categoryProject != project)
        {
            categoryProject = project;
            category = new();
            categoryRows = [];
        }
        if (!categoryRows.SequenceEqual(rows))
            RebuildCategories(rows);

        var migration = TagCatalog.MigrationPlan(state, choices);
        CategoryTitle.Text = rows.First(row => row.Key == category).Path;
        TagMigrationBanner.Visibility = VisibleWhen(migration.Length > 0);
        TagMigrationText.Text = $"有 {migration.Length} 个旧标签仍直接关联 Mod。确认迁移后，即可编辑分类。";
        MigrateTagButton.IsEnabled = !busy && project != 0;
        tagsEditable = !busy && project != 0 && migration.Length == 0;
        var selected = category.Tag is { };
        NewTagButton.IsEnabled = tagsEditable;
        NewSubtagButton.IsEnabled = tagsEditable && selected;
        EditTagButton.IsEnabled = tagsEditable && selected;
        DeleteTagButton.IsEnabled = tagsEditable && selected;
        TagWarning.IsEnabled = tagsEditable && selected;
        TagWarning.IsChecked = category.Tag is { } tag && ModCatalog.Warns(state, tag);
        TagWarning.Content = choices.Any(choice => choice.Id == category.Tag && !choice.IsLeaf)
            ? "分支安装冲突提醒" : "同标签安装冲突提醒";
    }

    private void RebuildCategories(CategoryRow[] rows)
    {
        // 定时刷新改变计数时保留用户已经展开的分支，以及正在浏览的分类。
        var expanded = ExpandedCategories(CategoryTree.Items).ToHashSet();
        var nodes = new Dictionary<string, TreeViewItem>(TagNames);
        categoryRows = rows;
        category = rows.Any(row => row.Key == category) ? category : new();
        loading = true;
        CategoryTree.Items.Clear();
        TreeViewItem? selectedNode = null;
        foreach (var row in rows)
        {
            var node = new TreeViewItem
            {
                Header = $"{row.Name}  ({row.Count})",
                ToolTip = row.Path,
                Tag = row.Key,
                IsExpanded = expanded.Contains(row.Key),
                Padding = new Thickness(1, 3, 0, 3)
            };
            if (row.Parent != null)
                nodes[row.Parent].Items.Add(node);
            else
                CategoryTree.Items.Add(node);
            if (row.Key.Tag != null)
                nodes.Add(row.Key.Tag, node);
            if (row.Key == category)
                selectedNode = node;
        }
        if (selectedNode != null)
        {
            var parents=rows.Where(row=>row.Key.Tag!=null).ToDictionary(row=>row.Key.Tag!,row=>row.Parent,TagNames);
            var cursor=category.Tag;
            var seen=new HashSet<string>(TagNames);
            while(cursor!=null && parents.TryGetValue(cursor,out var parent) && parent!=null &&
                  seen.Add(parent) && nodes.TryGetValue(parent,out var node))
            {
                node.IsExpanded=true;
                cursor=parent;
            }
            selectedNode.IsSelected = true;
        }
        loading = false;
    }

    private static IEnumerable<CategoryKey> ExpandedCategories(ItemCollection items)
    {
        var pending=new Stack<TreeViewItem>(items.OfType<TreeViewItem>());
        while(pending.TryPop(out var node))
        {
            if(node.IsExpanded && node.Tag is CategoryKey key)yield return key;
            foreach(var child in node.Items.OfType<TreeViewItem>())pending.Push(child);
        }
    }

    private void SelectCategory(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (!loading && installer != null && e.NewValue is TreeViewItem { Tag: CategoryKey key })
        {
            category = key;
            Render(refreshRecords:false);
        }
    }

    private void SelectModRows(object sender, SelectionChangedEventArgs e)
    {
        if (ModDetails != null) ModDetails.Visibility = VisibleWhen(Mods.SelectedItem != null);
        UpdateModActionButtons();

    }

    private async void MigrateTags(object sender, RoutedEventArgs e)
    {
        var id = CurrentId;
        if (busy || id == 0)
            return;
        var state = installer.Read(id);
        var plan = TagCatalog.MigrationPlan(state);
        if (plan.Length == 0)
            return;
        var lines = string.Join("\n", plan.Take(8).Select(entry => $"{entry.Label} · {entry.ModCount} 个 Mod"));
        var remaining = plan.Length > 8 ? $"\n另有 {plan.Length - 8} 个标签" : "";
        if (!Approve($"以下父标签直接关联了 Mod。确认后，程序会将这些归属移到各分类下的「未细分」末级标签。\n\n{lines}{remaining}", "迁移旧分类"))
            return;
        TagCatalog.Migrate(state);
        await Execute(() => installer.Save(id, state));
    }

    private async void SetTagWarning(object sender, RoutedEventArgs e) => await SaveTagWarning(TagWarning.IsChecked == true);

    private async Task SaveTagWarning(bool enabled)
    {
        if (!tagsEditable || category.Tag is not { } tag)
            return;
        var id = CurrentId;
        await Execute(() =>
        {
            var state = installer.Read(id);
            state.TagWarnings[tag] = enabled;
            installer.Save(id, state);
        });
    }

    private async void AddTag(object sender, RoutedEventArgs e) => await EditTagAsync(null, false);
    private async void AddSubtag(object sender, RoutedEventArgs e) => await EditTagAsync(category.Tag, false);
    private async void EditTag(object sender, RoutedEventArgs e) => await EditTagAsync(category.Tag, true);

    private async Task EditTagAsync(string? tag, bool edit)
    {
        if (!tagsEditable)
            return;
        var id = CurrentId;
        var state = installer.Read(id);
        var current = edit ? TagCatalog.Choices(state).FirstOrDefault(choice => choice.Id == tag) : null;
        if (edit && current == null)
            return;
        var dialog = new TagEditor(state, current, edit ? null : tag) { Owner = this };
        if (ShowModal(dialog) != true)
            return;
        if (await Execute(() => installer.Save(id, state)) && CurrentId == id)
        {
            category = new(dialog.SavedId);
            categoryRows = [];
            Render();
        }
    }

    private async void DeleteTag(object sender, RoutedEventArgs e)
    {
        if (!tagsEditable || category.Tag is not { } tag)
            return;
        var id = CurrentId;
        var state = installer.Read(id);
        var choices = TagCatalog.Choices(state);
        var branch = TagCatalog.Branch(choices, tag);
        var removed = state.ModTags.Values.Count(direct => direct.Any(branch.Contains));
        var label = choices.First(choice => choice.Id == tag).Label;
        var descendants = branch.Count > 1 ? $"及其 {branch.Count - 1} 个子标签" : "";
        if (!Approve($"删除「{label}」{descendants}？这会移除 {removed} 个 Mod 在此分支的分类关系。失去最后一个标签的 Mod 会出现在「未归类」。", "删除标签"))
            return;
        TagCatalog.Delete(state, tag);
        await Execute(() => installer.Save(id, state));
    }
}
