using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace WorkshopModManager;

public partial class MainWindow
{
    // 枚举顺序对应 MainWindow.xaml 中左侧导航的项目顺序。
    private enum Page { Mods, Settings, Author }

    private Page ActivePage => Navigation.SelectedIndex < 0 ? Page.Mods : (Page)Navigation.SelectedIndex;

    private void Navigate(object sender, SelectionChangedEventArgs e)
    {
        if (installer == null || !ReferenceEquals(e.Source, Navigation))
            return;
        var page = ActivePage;
        ModsPage.Visibility = VisibleWhen(page == Page.Mods);
        SettingsPage.Visibility = VisibleWhen(page == Page.Settings);
        AuthorPage.Visibility = VisibleWhen(page == Page.Author);
        Render();
    }

    private static Visibility VisibleWhen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void QueueSearch(object sender, RoutedEventArgs e)
    {
        if (installer == null)
            return;
        searchDelay.Stop();
        searchDelay.Start();
    }

    private sealed record ViewRecord(ulong Id,ProjectState State,WorkshopRepairRecord? Repair,bool Readable,string? Failure);
    private ViewRecord? cachedView;
    private void Render(bool refreshRecords=true)
    {
        var id=CurrentId;
        if(cachedView?.Id!=id)displayFiles=new();
        var snapshot=cachedView;
        if(refreshRecords||snapshot?.Id!=id)
        {
            var next=new ViewRecord(id,new ProjectState(),null,true,null);
            if(id!=0)
            {
                try{next=next with{State=installer.Read(id),Repair=WorkshopRepair.Read(installer.Storage,id)};}
                catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
                {next=new(id,new(),null,false,$"无法读取项目或恢复记录：{error.Message}");}
            }
            snapshot=cachedView=next;
        }
        if(snapshot==null)return;
        var (unused,state,repair,stateReadable,failure)=snapshot;
        lastErrors.TryGetValue(id,out var problem);
        problem=failure??problem;
        var available = id != 0 && state.ObservedVersion != null && problem == null;
        var title = titles.TryGetValue(id, out var name) ? name :
            (Projects.SelectedItem as ProjectRow)?.Label ?? "选择工坊项目";
        AddProjectButton.IsEnabled = !busy;

        switch (ActivePage)
        {
            case Page.Mods:
                RenderHome(state, repair, stateReadable, available, title, problem);
                var choices = id == 0 ? [] : TagCatalog.Choices(state);
                var tagIndex = new ModTagIndex(state, choices);
                RenderTags(state, id, choices, tagIndex);
                RenderMods(state, available, tagIndex, stateReadable && repair is not { Completed:false });
                break;
            case Page.Settings:
                SettingsProjectText.Text = title;
                StoragePanel.IsEnabled = !busy;
                break;
        }
    }

    private void RenderHome(ProjectState state, WorkshopRepairRecord? repairRecord,bool stateReadable,bool available, string title,string? problem)
    {
        var repair = repairRecord is {Completed:false};
        var published=repair && repairRecord?.BackupName==state.PublishedWorkshopRepair;
        var found = available || baselineDrift.ContainsKey(CurrentId);
        var drift = baselineDrift.TryGetValue(CurrentId, out var changed) && changed;
        var ready = available && !repair && !drift && state.Pending == null && state.Baseline?.Version == state.ObservedVersion &&
            string.Equals(state.Baseline?.Target, state.ObservedDirectory, StringComparison.OrdinalIgnoreCase) &&
            state.Baseline!=null && displayFiles.Get(state.Baseline.Snapshot)!=null;
        TitleText.Text = title;
        VersionText.Text = !stateReadable ? problem : published ? "新基线已提交；待完成暂存核对，不允许回写旧文件" : repair ? "有未完成的 Steam 工坊校验，装卸已暂停" :
            state.Pending != null ? "上次工坊事务待恢复，请保留暂存文件" :
            drift ? "工坊文件已变化或暂不可读。校验后可重建基线。" : problem ?? (available
            ? $"工坊版本 {state.ObservedVersion}  ·  {(ready ? "基线已建立" : "基线待确认")}" : "等待读取 Steam 工坊记录");
        PathText.Text = state.ObservedDirectory ?? "";
        PathText.ToolTip = PathText.Text;
        VersionText.ToolTip = VersionText.Text+"\n"+PathText.Text;
        VerifyIntegrityOnlyButton.IsEnabled=!busy && CurrentId!=0;
        ExternalCheckButton.IsEnabled=!busy && CurrentId!=0 && stateReadable;
        RefreshFileDisplayButton.IsEnabled=!busy && CurrentId!=0 && stateReadable;
        SteamProjectButton.IsEnabled = CurrentId != 0;
        BaselineButton.Content = state.Baseline != null ? "检查并重建基线…" : "建立工坊基线…";
        BaselineButton.IsEnabled = !busy && CurrentId!=0;
        if(repair || state.Pending!=null) BaselineButton.Content=published ? "继续核对已提交基线…" :
            repairRecord?.Restoring==true ? "继续恢复校验暂存…" : "重新建立基线…";
        ProtectionInfoButton.IsEnabled = !busy && CurrentId!=0;
        if (!stateReadable || repair || state.Pending != null || drift) ShowRecovery.IsChecked = true;
        VerifyWorkshopButton.IsEnabled = !busy && stateReadable && (found || repair) && state.Pending == null;
        VerifyWorkshopButton.Content = published ? "完成保护核对…" : repair ? "继续 Steam 校验…" : "用 Steam 校验并重建…";
        FreshBaselineButton.Visibility=VisibleWhen(CurrentId!=0);
        FreshBaselineButton.IsEnabled=!busy && CurrentId!=0;
        RestoreWorkshopButton.Visibility = VisibleWhen(repair);
        RestoreWorkshopButton.IsEnabled = !busy && stateReadable && !published && state.Pending==null;
        DetailsButton.IsEnabled = !busy && stateReadable && state.Baseline != null;
        RestoreButton.IsEnabled = !busy && ready && state.Installed != null;
    }

    private void RenderMods(ProjectState state, bool available, ModTagIndex tagIndex, bool workAllowed)
    {
        var workshopDrift = baselineDrift.TryGetValue(CurrentId, out var drifted) && drifted;
        modActionBlock = !workAllowed || state.Pending != null ? "工坊保护生效或记录无法读取。请检查「基线与恢复」。" :
            workshopDrift ? "工坊文件已变化。请先检查「基线与恢复」。" :
            !available ? "当前工坊项目不可用。" :
            busy && activeScan == null || applyingUpdate ? "程序正在处理另一项操作。" : null;
        var canInstall = modActionBlock == null;
        var pending = QueuedMods(state).ToHashSet(StringComparer.OrdinalIgnoreCase);
        AuditAllButton.IsEnabled = (!busy || activeScan != null) && CurrentId != 0 && state.Imported.Count > 0;
        ImportButton.IsEnabled = workAllowed && (!busy || activeScan != null);
        var removeCount = CheckedInstalledMods(state).Length;
        InstallButton.IsEnabled = canInstall && pending.Count > 0;
        UninstallButton.IsEnabled = canInstall && removeCount > 0;
        InstallButton.Content = $"批量安装（{pending.Count}）";
        UninstallButton.Content = $"批量卸载（{removeCount}）";
        InstallButton.ToolTip = modActionBlock ?? (pending.Count == 0 ? "请勾选尚未安装的 Mod。" : "安装所有已勾选且未安装的 Mod，包括被筛选隐藏的项目。");
        UninstallButton.ToolTip = modActionBlock ?? (removeCount == 0 ? "请勾选已安装的 Mod；高亮不会参与批量卸载。" : "卸载所有已勾选且已安装的 Mod；保留包文件。");
        ArrangeModButton.IsEnabled = CurrentId != 0 && workAllowed && !busy && state.Pending == null && state.Imported.Count > 0;
        Mods.IsEnabled = (!busy || activeScan != null) && !applyingUpdate && CurrentId != 0;
        Mods.Tag = canInstall;
        UpdateModActionButtons();
        var filter = category;
        var rows = Array.Empty<ModRow>();
        var regexMode = RegexSearch.IsChecked == true;
        RegexHelp.Visibility = VisibleWhen(regexMode);
        var errorText = "";
        try
        {
            var useRegex = regexMode && SearchText.Text.Length > 0;
            var search = new ModSearch(SearchText.Text, useRegex);
            rows = ModRows(state, tagIndex, filter, search, useRegex, available).ToArray();
        }
        catch (RegexParseException error)
        {
            errorText = $"正则无效（第 {error.Offset + 1} 个字符附近）。检查括号或转义，或关闭正则。";
        }
        catch (RegexMatchTimeoutException)
        {
            errorText = "正则超时。请简化表达式或缩小分类。";
        }
        if (errorText.Length > 0)
        {
            // 无效表达式不应造成列表或勾选丢失。回到当前分类，保留所有草稿。
            rows = ModRows(state, tagIndex, filter, new ModSearch("", false), false, available).ToArray();
            errorText += " 当前分类全部显示；保留勾选，暂停批量勾选。";
        }
        SelectAllButton.IsEnabled = InvertButton.IsEnabled = Mods.IsEnabled && errorText.Length == 0 && rows.Length > 0;
        var hidden = pending.Count - rows.Count(row => pending.Contains(row.Key));
        var resultText = SearchText.Text.Length != 0 || filter.Tag != null || filter.Untagged
            ? $"找到 {rows.Length} 个 Mod。" : "";
        SearchStatus.Text = errorText.Length > 0 ? errorText : resultText;
        if (workshopDrift)
            SearchStatus.Text = "工坊文件已变化。请在 Mod 管理中打开「基线与恢复」，检查原因后再装卸。 " + SearchStatus.Text;
        SearchStatus.Visibility = VisibleWhen(SearchStatus.Text.Length > 0);
        var visibleChecked = rows.Count(row => row.Checked);
        var outside = hidden > 0 ? $"（筛选外 {hidden}）" : "";
        DraftSelectionStatus.Text = $"当前列表已勾选 {visibleChecked}/{rows.Length} · 待安装 {pending.Count}{outside} · 待卸载 {removeCount} · 已安装 {state.Installed?.Mods.Length ?? 0}";
        if (Mods.ItemsSource is IEnumerable<ModRow> prior && prior.SequenceEqual(rows))
            return;
        var selected = Mods.SelectedItems.OfType<ModRow>().Select(row => row.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Mods.ItemsSource = rows;
        foreach (var row in rows.Where(row => selected.Contains(row.Key)))
            Mods.SelectedItems.Add(row);
    }

    private IEnumerable<ModRow> ModRows(ProjectState state, ModTagIndex tagIndex, CategoryKey filter,
        ModSearch search, bool useRegex, bool available)
    {
        var active = (state.Installed?.Mods ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selected = state.Selected.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var snapshots = state.ModRevisions.ToDictionary(revision => revision.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var revision in state.Installed?.Revisions ?? [])
            snapshots[revision.Key] = revision;
        // 除单次正则匹配的超时外，还限制整轮搜索累计花在正则匹配上的时间。
        var searchTime = new Stopwatch();
        foreach (var key in tagIndex.Keys)
        {
            var direct = ModCatalog.Tags(state, key);
            if (filter.Untagged && direct.Length > 0 ||
                filter.Tag is { } selectedTag && !tagIndex.Contains(selectedTag, key))
                continue;
            var package = ModCatalog.Info(state, key);
            var source = ModCatalog.Source(state, key);
            var label = ModCatalog.DisplayName(package, source);
            var tags = string.Join(" · ", direct.Select(tagIndex.Label));
            if (useRegex)
                searchTime.Start();
            var matches = search.Matches(label, package?.Author, package?.OriginalFile ?? source, tags);
            searchTime.Stop();
            if (searchTime.ElapsedMilliseconds > 150)
                throw new RegexMatchTimeoutException();
            if (!matches)
                continue;
            var installed = active.Contains(key);
            snapshots.TryGetValue(key, out var revision);
            var projectFile = installer.FindProjectModFile(CurrentId, state, key);
            var local = displayFiles.Get(projectFile);
            var hasBaseline = local!=null && package?.Size==local.Bytes;
            var status = installed ? available ? "已安装" : "已安装记录 · 工坊不可用" : "未安装";
            var version = revision?.Fingerprint is { } fingerprint ? $"版次 {ModVersions.Short(fingerprint)}" :
                revision != null ? $"快照 {revision.Package.Modified.ToLocalTime():yyyy-MM-dd HH:mm}" :
                package != null ? $"项目副本 · {package.Modified.ToLocalTime():yyyy-MM-dd HH:mm}" : "";
            if(!hasBaseline) version=string.IsNullOrEmpty(version) ? "项目副本待重建" : version+" · 项目副本待重建";
            CoverFile? cover = null;
            if (local!=null && package?.HasCover!=false)
                cover=new(projectFile!,local.Bytes,local.Modified,null);
            else if (revision!=null && revision.Package.HasCover!=false && displayFiles.Get(revision.Snapshot) is { } saved)
                cover=new(revision.Snapshot,saved.Bytes,saved.Modified,revision.Fingerprint);
            var audit = LastAudit(CurrentId,state,key);
            yield return new(key, source, label, package?.Author, tags.Length == 0 ? "无标签" : tags,
                status, selected.Contains(key), installed, version, cover, projectFile, audit?.Label ?? "未核验",
                audit?.Details ?? "点击核验以读取完整项目副本，计算 SHA-256。不会自动重建基线。", audit?.State.ToString() ?? "Unchecked");
        }
    }
}
