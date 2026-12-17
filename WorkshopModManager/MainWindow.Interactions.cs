using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WorkshopModManager;

public partial class MainWindow
{
    private const string ModDragFormat = "WorkshopModManager.ModSelection";
    private sealed record ModDrag(ulong Project, string[] Keys);
    private Point modDragStart;
    private ModRow? modMenuTarget;
    private ModDrag? draggedMods;

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(ModDragFormat, false) && e.Data.GetData(ModDragFormat, false) is ModDrag mods)
        {
            e.Effects = DropTag(mods, e.OriginalSource as DependencyObject) != null ? DragDropEffects.Copy : DragDropEffects.None;
            DropStatus.Text = e.Effects == DragDropEffects.Copy ? "松开鼠标，归入此标签" : "请将 Mod 拖到末级标签";
        }
        else if (e.Data.GetDataPresent(DataFormats.FileDrop, false) && e.Data.GetData(DataFormats.FileDrop, false) is string[] files)
        {
            e.Effects = files.Any(IsModFile) && !applyingUpdate ? DragDropEffects.Copy : DragDropEffects.None;
            DropStatus.Text = e.Effects == DragDropEffects.Copy ? "松开鼠标，导入 VPKMOD" : "请选择 .vpkmod 文件";
        }
        else
            return;
        DropStatus.Visibility = Visibility.Visible;
        DragFeedback.Text = DropStatus.Text;
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        var position = e.GetPosition(this);
        if (!new Rect(RenderSize).Contains(position))
            ResetDropHint();
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        var drag = e.Data.GetDataPresent(ModDragFormat, false) ? e.Data.GetData(ModDragFormat, false) as ModDrag : null;
        var destination = drag == null ? null : DropTag(drag, e.OriginalSource as DependencyObject);
        var files = e.Data.GetDataPresent(DataFormats.FileDrop, false) ? e.Data.GetData(DataFormats.FileDrop, false) as string[] : null;
        if (drag == null && files == null)
            return;
        e.Handled = true;
        ResetDropHint();
        if (!await WaitForScan())
        {
            Report("当前操作正在进行，请完成后再拖放。");
            return;
        }
        if (drag != null)
        {
            if (destination == null || drag.Project != CurrentId)
            {
                Report("请选择当前项目的末级标签作为拖放目标。");
                return;
            }
            await Execute(() =>
            {
                var state = installer.Read(drag.Project);
                TagCatalog.Assign(state, drag.Keys, [destination], replace: false);
                installer.Save(drag.Project, state);
            });
            return;
        }
        var packages = files!.Where(IsModFile).ToArray();
        if (packages.Length == 0)
        {
            Alert("请选择 .vpkmod 文件。");
            return;
        }
        await ImportFiles(packages);
    }

    private void ResetDropHint()
    {
        DropStatus.Visibility = Visibility.Collapsed;
        DropStatus.Text = "";
        DragFeedback.Text = "";
    }

    private string? DropTag(ModDrag drag, DependencyObject? source)
    {
        if ((!tagsEditable && activeScan == null) || drag.Project != CurrentId)
            return null;
        var node = Ancestor<TreeViewItem>(source);
        var tag = (node?.Tag as CategoryKey)?.Tag;
        return tag != null && !categoryRows.Any(row => row.Parent == tag) ? tag : null;
    }

    private void BeginModDrag(object sender, MouseButtonEventArgs e)
    {
        if (!tagsEditable || sender is not FrameworkElement { DataContext: ModRow row })
            return;
        modDragStart = e.GetPosition(Mods);
        var keys = Mods.SelectedItems.OfType<ModRow>().Select(selected => selected.Key).ToArray();
        draggedMods = new(CurrentId, keys.Contains(row.Key, TagNames) ? keys : [row.Key]);
    }

    private void ContinueModDrag(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            draggedMods = null;
            return;
        }
        if (draggedMods is not { } drag)
            return;
        var point = e.GetPosition(Mods);
        if (Math.Abs(point.X - modDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(point.Y - modDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        draggedMods = null;
        DragDrop.DoDragDrop(Mods, new DataObject(ModDragFormat, drag), DragDropEffects.Copy);
        ResetDropHint();
    }

    private void SelectModForMenu(object sender, MouseButtonEventArgs e)
    {
        modMenuTarget = Ancestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext as ModRow;
        if (modMenuTarget is { } row && !Mods.SelectedItems.Contains(row))
            Mods.SelectedItem = row;
    }

    private void OpenModMenu(object sender, ContextMenuEventArgs e)
    {
        var row = e.CursorLeft < 0
            ? Ancestor<ListBoxItem>(Keyboard.FocusedElement as DependencyObject)?.DataContext as ModRow ?? Mods.SelectedItem as ModRow
            : Ancestor<ListBoxItem>(Mouse.DirectlyOver as DependencyObject)?.DataContext as ModRow ?? modMenuTarget;
        modMenuTarget = null;
        if (row == null || CurrentId == 0)
        {
            e.Handled = true;
            return;
        }
        var id = CurrentId;
        var state = installer.Read(id);
        var items = Mods.ContextMenu.Items.OfType<MenuItem>().ToArray();
        foreach (var item in items)
            item.DataContext = row;
        items[1].IsEnabled = row.ProjectFile != null;
        var group = items[2];
        group.IsSubmenuOpen = false;
        group.Items.Clear();
        var direct = ModCatalog.Tags(state, row.Key);
        var source = category.Tag is { } active && direct.Contains(active, TagNames) ? active : null;
        var children = TagCatalog.Choices(state).ToLookup(tag => tag.Parent, TagNames);
        group.ToolTip = source == null && direct.Length > 1 ? "保留已有分组，并加入所选分组。" : "移动当前 Mod，不更改安装状态。";
        foreach (var tag in children[null])
            group.Items.Add(BuildGroupMenu(tag, children, id, row.Key, source, direct));
        if (group.Items.Count == 0)
            group.Items.Add(new MenuItem { Header = "还没有分组，请先新建标签", IsEnabled = false });
        group.IsEnabled = tagsEditable;
        items[3].IsEnabled = !busy && state.Pending == null;
        items[4].IsEnabled = !busy && state.Pending == null && !row.Installed;
    }

    private void OpenGroupOnHover(object sender, MouseEventArgs e)
    {
        if (sender is MenuItem { IsEnabled: true, HasItems: true } item)
            item.IsSubmenuOpen = true;
    }

    private MenuItem BuildGroupMenu(TagChoice tag, ILookup<string?, TagChoice> children, ulong id,
        string key, string? source, string[] direct)
    {
        var entry = new MenuItem
        {
            Header = new TextBlock { Text = tag.Name, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 220 },
            ToolTip = tag.Label
        };
        System.Windows.Automation.AutomationProperties.SetName(entry, tag.Name);
        if (!tag.IsLeaf)
        {
            foreach (var child in children[tag.Id])
                entry.Items.Add(BuildGroupMenu(child, children, id, key, source, direct));
        }
        else
        {
            entry.IsEnabled = !direct.Contains(tag.Id, TagNames) || source != null && !TagNames.Equals(source, tag.Id);
            entry.Click += async (_, args) =>
            {
                args.Handled = true;
                if (id != CurrentId || !await WaitForScan() || id != CurrentId)
                    return;
                await Execute(() =>
                {
                    var state = installer.Read(id);
                    if (state.Pending != null || !state.Imported.Contains(key, TagNames) ||
                        TagCatalog.MigrationPlan(state).Length != 0)
                        throw new InvalidOperationException("当前不能调整分组，请刷新后重试。");
                    var current = ModCatalog.Tags(state, key);
                    var from = source != null && current.Contains(source, TagNames) ? source : null;
                    TagCatalog.Assign(state, [key], [tag.Id], replace: from == null && current.Length <= 1, remove: from);
                    installer.Save(id, state);
                    Report($"已将 Mod 归入「{tag.Label}」。");
                });
            };
        }
        return entry;
    }

    private void OpenCategoryMenu(object sender, ContextMenuEventArgs e)
    {
        var node = e.CursorLeft < 0 ? CategoryTree.SelectedItem as TreeViewItem :
            Ancestor<TreeViewItem>(Mouse.DirectlyOver as DependencyObject);
        var menu = CategoryTree.ContextMenu;
        menu.Items.Clear();
        var create = new MenuItem { Header = "新建一级标签", IsEnabled = tagsEditable };
        create.Click += AddTag;
        menu.Items.Add(create);
        if (node?.Tag is not CategoryKey { Tag: not null } key)
            return;
        node.IsSelected = true;
        if (category != key)
        {
            category = key;
            Render();
        }
        AddCategoryMenuItem(menu, "新建子标签", AddSubtag);
        AddCategoryMenuItem(menu, "编辑或移动此标签", EditTag);
        var warning = new MenuItem
        {
            Header = "安装同类 Mod 时提醒",
            IsCheckable = true,
            IsChecked = TagWarning.IsChecked == true,
            IsEnabled = tagsEditable
        };
        warning.Click += async (_, _) => await SaveTagWarning(warning.IsChecked);
        menu.Items.Add(warning);
        menu.Items.Add(new Separator());
        AddCategoryMenuItem(menu, "删除此标签…", DeleteTag);
    }

    private void AddCategoryMenuItem(ContextMenu menu, string label, RoutedEventHandler handler)
    {
        var item = new MenuItem { Header = label, IsEnabled = tagsEditable };
        item.Click += handler;
        menu.Items.Add(item);
    }

    private static T? Ancestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source != null)
        {
            if (source is T element)
                return element;
            source = source is FrameworkContentElement content ? content.Parent :
                source is Visual ? VisualTreeHelper.GetParent(source) : null;
        }
        return null;
    }
}
