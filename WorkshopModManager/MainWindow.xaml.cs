using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace WorkshopModManager;

// 这个文件连接窗口按钮和实际操作。导航、标签管理和应用更新分布在对应的 MainWindow 部分文件中。
public partial class MainWindow : Window
{
    private readonly SteamLibrary steam = new(Environment.GetEnvironmentVariable("WORKSHOP_MOD_STEAM_ROOT"));
    private readonly Installer installer;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer searchDelay = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly HashSet<ulong> tracked = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, string> titles = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, string> lastErrors = new();
    private bool busy;
    private bool loading;
    private Task<bool>? activeScan;
    private Task logWrite = Task.CompletedTask;
    private string? previousMonitorError;

    private record ProjectRow(ulong Id, string Label);
    private record ModRow(string Key, string Source, string Label, string? Author, string TagsLabel, string Status, bool Checked,
        bool Installed, string VersionText, CoverFile? Cover, string? ProjectFile, string AuditText, string AuditTip, string AuditState)
    {
        public string CornerStatus => Installed ? "✓ 已安装" : "未安装";
        public string Metadata => string.IsNullOrWhiteSpace(Author) ? TagsLabel : $"{Author}  ·  {TagsLabel}";
    }

    private readonly string? setupDataChoice;
    public MainWindow() : this(null) { }
    internal MainWindow(string? setupDataChoice)
    {
        this.setupDataChoice = setupDataChoice;
        InitializeComponent();
        AboutVersion.Text = $"{UpgradeRecords.CurrentVersion.ToString(3)} · Windows x64";
        var directory = UpgradeRecords.DataDirectory;
        installer = new Installer(directory, steam.Resolve, Report);
        installer.Progress = PublishProgress;
        StoragePanel.UseInstaller(installer);
        StoragePanel.DataRootRequested += async () => await PickDataRoot();
        StoragePanel.AdvancedRequested += async settings => await SetAdvancedFolders(settings);
        InitializeUpdates();
        timer.Tick += async (_, _) => { if (!busy) await Scan(false); };
        searchDelay.Tick += (_, _) =>
        {
            searchDelay.Stop();
            if (ActivePage == Page.Mods)
                Render(refreshRecords:false);
        };
        tracked.Add(SteamLibrary.Zed);
        if (Directory.Exists(directory))
            foreach (var folder in Directory.EnumerateDirectories(directory))
                if (ulong.TryParse(Path.GetFileName(folder), out var id))
                    tracked.Add(id);
        FillProjects(SteamLibrary.Zed);
        Navigation.SelectedIndex = (int)Page.Mods;
    }

    private async void OnLoad(object sender, RoutedEventArgs e)
    {
        if (setupDataChoice != null)
        {
            // The installed updater can be releasing its marker just after Setup launches this window.
            for (var i = 0; i < 20 && UpdateStage.IsSetupActive(installer.Storage); i++) await Task.Delay(250);
            if (await ChangeDataRoot(setupDataChoice)) return;
        }
        GuideBanner.Visibility = VisibleWhen(!File.Exists(Path.Combine(installer.Storage, DataLocation.GuideFile)));
        StartUpdates();
        await Scan(true);
        timer.Start();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (busy)
        {
            e.Cancel = true;
            dataTransfer?.Cancel();
            if(ownWorkshopCommand!=null) CancelWorkshop(null,null);
            if(auditSource != null) CancelAudit(CancelAuditButton,new RoutedEventArgs());
            return;
        }
        timer.Stop();
        searchDelay.Stop();
        updateTimer.Stop();
        updateLifetime.Cancel();
    }

    private ulong CurrentId => (Projects.SelectedItem as ProjectRow)?.Id ?? 0;

    private void FillProjects(ulong selected)
    {
        loading = true;
        Projects.ItemsSource = tracked.OrderBy(id => id != SteamLibrary.Zed).ThenBy(id => id)
            .Select(id => new ProjectRow(id, ShortProjectLabel(id))).ToList();
        Projects.SelectedItem = ((IEnumerable<ProjectRow>)Projects.ItemsSource).FirstOrDefault(row => row.Id == selected);
        loading = false;
        Render();
    }

    // 每轮只核对已加入侧栏的项目。相同项目在多个 Steam 库出现时，提示用户处理安装位置。
    private async Task Scan(bool announce)
    {
        var ids = tracked.ToArray();
        var scan = Execute(() =>
        {
            var installed = steam.ReadInstalled().ToLookup(project => project.Id);
            foreach (var id in ids)
            {
                var targets = installed[id].ToArray();
                if (targets.Length != 1)
                {
                    baselineDrift.TryRemove(id, out _);
                    lastErrors[id] = targets.Length == 0 ? "本机 Steam 尚未安装此项目。" : "在多个 Steam 库里发现此项目。";
                    continue;
                }
                baselineDrift.TryAdd(id, false);
                try
                {
                    var state = installer.Refresh(targets[0]);
                    try { baselineDrift[id] = installer.IsBaselineDrifted(targets[0], state); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        baselineDrift[id] = true;
                    }
                    titles[id] = targets[0].ReadTitle();
                    lastErrors.TryRemove(id, out _);
                }
                catch (Exception error)
                {
                    baselineDrift[id] = true;
                    if (!lastErrors.TryGetValue(id, out var prior) || prior != error.Message)
                        Report($"项目 {id} · {error.Message}");
                    lastErrors[id] = error.Message;
                }
            }
            if (announce)
                Report($"Steam 本地已登记 {installed.Count} 个 CS2 工坊项目。");
        }, announce, monitoring: true);
        activeScan = scan;
        try { await scan; }
        finally { if (ReferenceEquals(activeScan, scan)) activeScan = null; }
    }

    private async void BrowseProjects(object sender, RoutedEventArgs e)
    {
        if (busy)
            return;
        var picker = new ProjectPicker([], tracked, steam.ReadInstalled) { Owner = this };
        if (ShowModal(picker) == true && await Execute(() => Register(picker.ProjectId)))
        {
            tracked.Add(picker.ProjectId);
            FillProjects(picker.ProjectId);
        }
    }

    private void OpenSteamProject(object sender, RoutedEventArgs e)
    {
        if (CurrentId == 0)
            return;
        try { SteamWorkshopLink.Open(CurrentId); }
        catch (Exception error) { Alert($"无法打开 Steam 工坊页面。{error.Message}"); }
    }

    private void SelectProject(object sender, SelectionChangedEventArgs e) { if (!loading) Render(); }

    private void Register(ulong id)
    {
        var item = steam.Resolve(id);
        installer.Refresh(item);
        titles[id] = item.ReadTitle();
    }

    private static string ShortProjectLabel(ulong id) => id == SteamLibrary.Zed ? $"ZED Addons · {id}" : id.ToString();

    private async void Import(object sender, RoutedEventArgs e)
    {
        if (!await WaitForScan())
            return;
        var picker = new OpenFileDialog { Multiselect = true, Filter = "CS2 VPKMOD (*.vpkmod)|*.vpkmod" };
        timer.Stop();
        try
        {
            if (picker.ShowDialog(this) == true)
                await ImportFiles(picker.FileNames);
        }
        finally { timer.Start(); }
    }

    private static bool IsModFile(string path) =>
        Path.GetExtension(path).Equals(".vpkmod", StringComparison.OrdinalIgnoreCase);

    // 导入按钮和拖放共用入口。根据包内目标筛选本地工坊项目，必要时让用户选择。
    private async Task ImportFiles(string[] files)
    {
        if (files.Length == 0)
            return;
        var id = CurrentId;
        WorkshopItem[] candidates = [];
        long bytes = 0;
        if (!await Execute(() =>
        {
            var packages = files.Select(path => ModPackage.Read(path)).ToArray();
            bytes = packages.Sum(package => package.Size);
            var common = packages.Select(package => package.WorkshopIds.AsEnumerable())
                .Aggregate((left, right) => left.Intersect(right)).ToHashSet();
            if (common.Count == 0)
                throw new InvalidOperationException("这批包没有共同的工坊目标，请按项目分别导入。");
            candidates = steam.ReadInstalled().Where(item => common.Contains(item.Id)).ToArray();
            if (candidates.Length == 0)
                throw new InvalidOperationException($"这些包声明的目标尚未通过 Steam 安装。工坊 ID {string.Join(", ", common)}");
        }))
            return;
        if (!candidates.Any(item => item.Id == id))
        {
            var picker = new ProjectPicker(candidates, tracked) { Owner = this, Title = "为这批 VPKMOD 选择工坊项目" };
            if (ShowModal(picker) != true)
                return;
            id = picker.ProjectId;
        }
        if (!Approve($"将 {files.Length} 份 VPKMOD 复制到当前项目的 Mod 目录，预计写入 {bytes / 1_000_000d:N1} MB。\n\n{installer.ProjectModDirectory(id)}\n\n之后使用项目副本查看和安装。外部原文件会留在原处。",
            "导入到当前项目"))
            return;
        if (await Execute(() =>
        {
            Register(id);
            installer.Import(steam.Resolve(id), files, selectImported: false);
        }))
        {
            tracked.Add(id);
            category = new();
            categoryRows = [];
            SearchText.Clear();
            FillProjects(id);
            Navigation.SelectedIndex = (int)Page.Mods;
        }
    }

    private async void ViewBaseline(object sender, RoutedEventArgs e)
    {
        var id = CurrentId;
        ContentDetails? details = null;
        if (!await Execute(() => details = installer.DescribeBaseline(id)))
            return;
        var canMove = !string.Equals(details!.Folder, installer.SnapshotFolder(id), StringComparison.OrdinalIgnoreCase);
        var dialog = new ContentsWindow("工坊基线详情", details, canMove) { Owner = this };
        if (ShowModal(dialog) == true &&
            Approve($"将当前项目已保存的基线移到此目录。\n{installer.SnapshotFolder(id)}", "确认迁移基线"))
            await Execute(() => installer.RelocateBaseline(id));
    }

    private async void ViewMod(object sender, RoutedEventArgs e)
    {
        var row = (sender as FrameworkElement)?.DataContext as ModRow ?? Mods.SelectedItem as ModRow;
        var id = CurrentId;
        if (row == null || !await WaitForScan() || id != CurrentId)
            return;
        ContentDetails? details = null;
        if (await Execute(() => details = installer.DescribeLocalMod(id, row.Key)))
            ShowModal(new ContentsWindow(row.Label, details!, browsePackage: true) { Owner = this });
    }

    private async void RevealMod(object sender, RoutedEventArgs e)
    {
        if (SelectedMod(sender) is not { } row)
            return;
        var id = CurrentId;
        if (!await WaitForScan() || id == 0 || id != CurrentId)
            return;
        string? projectFile = null;
        if (!await Execute(() => projectFile = installer.GetExplorerProjectModFile(id, row.Key)) || id != CurrentId)
            return;
        if (projectFile == null)
        {
            Alert("项目副本不存在。可使用「重建 Mod 基线」重新登记。");
            return;
        }
        try { FileBrowser.RevealFile(projectFile); }
        catch (Exception error) { Alert(error.Message); }
    }

    // 对话框打开时暂停工坊扫描，避免用户确认过程中后台刷新所依据的状态。
    private bool? ShowModal(Window dialog)
    {
        var restart = timer.IsEnabled;
        timer.Stop();
        try { return dialog.ShowDialog(); }
        finally { if (restart) timer.Start(); }
    }

    private async void Install(object sender, RoutedEventArgs e)
    {
        var id = CurrentId;
        if (!await WaitForScan() || id != CurrentId)
            return;
        if (Mods.Tag is not true) return;
        string[] selected = [];
        if (await Execute(() => selected = QueuedMods(installer.Read(id))) && id == CurrentId)
            await ChangeMods(id, selected);
    }

    private ModRow? SelectedMod(object sender) =>
        (sender as FrameworkElement)?.DataContext as ModRow ?? Mods.SelectedItem as ModRow;

    private async void InstallSingle(object sender, RoutedEventArgs e) => await ChangeSingle(sender, remove: false);
    private async void ChangeSingleMod(object sender, RoutedEventArgs e) => await ChangeSingle(sender, remove: true);

    private async Task ChangeSingle(object sender, bool remove)
    {
        var id = CurrentId;
        var row = SelectedMod(sender);
        if (row == null || id == 0 || !await WaitForScan() || id != CurrentId || Mods.Tag is not true) return;
        string[] keys = [];
        if (await Execute(() =>
        {
            var state = installer.Read(id);
            var installed = state.Installed?.Mods.Contains(row.Key, StringComparer.OrdinalIgnoreCase) == true;
            if (remove ? installed : !installed && installer.HasModBaseline(id, state, row.Key)) keys = [row.Key];
        }) && id == CurrentId) await ChangeMods(id, keys, remove);
    }

    private string? modActionBlock;
    private void UpdateModActionButtons()
    {
        if (SingleInstallButton == null || SingleUninstallButton == null || Mods == null) return;
        var row = Mods.SelectedItem as ModRow;
        var current = row != null && Mods.SelectedItems.Count == 1;
        var installBlock = modActionBlock ?? (!current ? "请只高亮一项 Mod。" : row!.Installed ? "该 Mod 已安装。" :
            row.Status == "待重建基线" ? "项目副本缺失、大小异常或未登记基线；请先检查。" : null);
        var uninstallBlock = modActionBlock ?? (!current ? "请只高亮一项 Mod。" : row!.Installed ? null : "该 Mod 尚未安装。");
        SingleInstallButton.IsEnabled = installBlock == null;
        SingleUninstallButton.IsEnabled = uninstallBlock == null;
        SingleInstallButton.ToolTip = installBlock ?? "仅安装详情中的这个 Mod，不改变当前勾选。";
        SingleUninstallButton.ToolTip = uninstallBlock ?? "仅卸载详情中的这个 Mod，保留包文件。";
    }

    internal static string[] CheckedInstalledMods(ProjectState state) =>
        (state.Installed?.Mods ?? []).Intersect(state.Selected, StringComparer.OrdinalIgnoreCase).ToArray();

    private async void UninstallSelected(object sender, RoutedEventArgs e)
    {
        var id = CurrentId;
        if (id == 0 || !await WaitForScan() || id != CurrentId || Mods.Tag is not true) return;
        string[] selected = [];
        if (await Execute(() => selected = CheckedInstalledMods(installer.Read(id))) && id == CurrentId)
            await ChangeMods(id, selected, remove: true);
    }

    // 这里安排冲突提醒、基线和快照确认。确认完成后才交给 Installer 写工坊文件。
    private async Task ChangeMods(ulong id, string[] keys, bool remove = false, bool update = false)
    {
        if (keys.Length == 0 || !await WaitForScan() || id != CurrentId)
            return;
        WorkshopItem? item = null;
        ProjectState? state = null;
        if (!await Execute(() =>
        {
            installer.Game.RequireClosed();
            item = steam.Resolve(id);
            state = installer.Read(id);
        }))
            return;

        var workshop = item!;
        var project = state!;
        var pendingRepair = WorkshopRepair.IsPending(installer.Storage, id);
        if (pendingRepair || project.Pending!=null)
        {
            Alert("保护正在生效。请在「基线与恢复」查看恢复详情；不能并行装卸或重建基线。");
            return;
        }
        var missingBaseline = project.Baseline == null || !File.Exists(project.Baseline.Snapshot) ||
            project.Baseline.Version != workshop.Version ||
            !string.Equals(project.Baseline.Target, workshop.Directory, StringComparison.OrdinalIgnoreCase);
        if (missingBaseline && !remove)
        {
            var choice = new BaselineChoice(pendingRepair) { Owner = this };
            if (ShowModal(choice) != true)
                return;
            // A new baseline invalidates this pre-baseline selection. This action
            // ends at baseline publication; installing needs a new explicit selection.
            if (choice.Action == BaselineAction.VerifySteam)
                await VerifyBaseline(id);
            else if (choice.Action == BaselineAction.UseLocal)
                await ExecuteWorkshopAction(stop =>
                {
                    var clean=installer.InspectBaseline(workshop,stop);
                    installer.EstablishExternallyVerified(workshop,clean,stop);
                    baselineDrift[id]=false;
                });
            return;
        }
        var desired = ModCatalog.Apply(project, keys, remove);
        var legacy = ModCatalog.LegacyMods(project, desired, update ? keys : []);
        var conflicts = remove ? [] : ModCatalog.Conflicts(project, keys);
        if (conflicts.Length > 0)
        {
            var warning = string.Join("\n\n", conflicts.Select(conflict =>
                $"{conflict.Tag}\n  {string.Join("、", conflict.Mods)}"));
            if (!Approve($"以下已启用提醒的标签将同时应用到多个 Mod。继续安装这些 Mod？\n\n{warning}", "标签冲突提醒"))
                return;
        }

        var known = project.ModRevisions.Select(revision => revision.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var capture = (update ? desired.Intersect(keys, StringComparer.OrdinalIgnoreCase) : desired.Except(known, StringComparer.OrdinalIgnoreCase))
            .Union(legacy, StringComparer.OrdinalIgnoreCase).ToArray();
        {
            var kind = remove ? "卸载" : update ? "更新" : "安装";
            var names = string.Join("\n", keys.Select(key => ModCatalog.Label(project, key)));
            var snapshots = capture.Length > 0
                ? $"\n\n以下 Mod 将使用当前项目的 Mod 副本记录安装版次。\n{installer.ProjectModDirectory(id)}\n" +
                    string.Join("\n", capture.Select(key => ModCatalog.Label(project, key)))
                : "";
            var migration = legacy.Length > 0
                ? $"\n\n旧版记录缺少安装快照，以下 Mod 将从现有源包重建。请确认来源和版本。\n{string.Join("\n", legacy.Select(key => ModCatalog.Label(project, key)))}"
                : "";
            if (!Approve($"项目 {id} · {kind}\n{names}{migration}{snapshots}", $"确认{kind} Mod"))
                return;
        }
        await Execute(() => installer.ChangeMods(workshop,keys,remove,update,allowLegacyRebuild:legacy.Length>0));
    }

    private async void Restore(object sender, RoutedEventArgs e)
    {
        var id = CurrentId;
        if (Approve($"撤销本工具对工坊项目 {id} 的安装并切回已确认的索引。", "确认还原"))
            await Execute(() => installer.Restore(steam.Resolve(id)));
    }

    private async void ToggleMod(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: ModRow row } checkBox)
            return;
        var check = checkBox.IsChecked == true;
        var id = CurrentId;
        if (!await WaitForScan() || id == 0 || id != CurrentId ||
            !SaveDraft(id, state =>
            {
                if (!state.Imported.Contains(row.Key, TagNames))
                    return false;
                state.Selected.RemoveAll(path => TagNames.Equals(path, row.Key));
                if (check)
                    state.Selected.Add(row.Key);
                return true;
            }))
        {
            if (ReferenceEquals(checkBox.DataContext, row))
                checkBox.SetCurrentValue(CheckBox.IsCheckedProperty, row.Checked);
        }
    }

    private async Task<bool> WaitForScan()
    {
        if (activeScan is { } scan)
            await scan;
        return !busy && !applyingUpdate;
    }

    private static string[] QueuedMods(ProjectState state) =>
        state.Selected.Except(state.Installed?.Mods ?? [], StringComparer.OrdinalIgnoreCase).ToArray();

    private async void SelectAllMods(object sender, RoutedEventArgs e) => await SelectVisibleMods(false);
    private async void InvertMods(object sender, RoutedEventArgs e) => await SelectVisibleMods(true);

    // 草稿与游戏中的安装状态分离。只更改此刻可见的项目，筛选范围外的勾选保留。
    private async Task SelectVisibleMods(bool invert)
    {
        if (Mods.ItemsSource is not IEnumerable<ModRow> visible)
            return;
        var keys = visible.Select(row => row.Key).ToArray();
        var id = CurrentId;
        if (keys.Length == 0 || !await WaitForScan() || id == 0 || id != CurrentId)
            return;
        SaveDraft(id, state =>
        {
            var imported = state.Imported.ToHashSet(TagNames);
            state.Selected = ModCatalog.ChangeSelection(state.Selected, keys.Where(imported.Contains), invert).All.ToList();
            return true;
        });
    }

    private bool SaveDraft(ulong id, Func<ProjectState, bool> change)
    {
        try
        {
            var state = installer.Read(id);
            if (!change(state))
                return false;
            installer.Save(id, state);
            Render();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Report($"无法保存勾选：{error.Message}");
            return false;
        }
    }

    // 将耗时操作放到后台，避免窗口卡住。busy 让工坊扫描和 Mod 操作依次执行。
    private Task<bool> Execute(Action action, bool showError = true, bool monitoring = false) =>
        ExecuteAsync(() => Task.Run(action), showError, monitoring);

    private async Task<bool> ExecuteAsync(Func<Task> action, bool showError = true, bool monitoring = false, Action? beforeErrorDialog = null)
    {
        if (busy || applyingUpdate)
            return false;
        busy = true;
        if (!monitoring)
        {
            ActivityText.Text = "正在处理…";
            TaskProgress.Value = 0;
            TaskProgress.IsIndeterminate = true;
            TaskProgress.Visibility = Visibility.Visible;
            Render();
        }
        try
        {
            await action();
            previousMonitorError = null;
            return true;
        }
        catch (OperationCanceledException)
        {
            Report(dataTransfer != null ? "已取消；旧数据和活动位置未变。" :
                ownWorkshopCommand!=null ? "管理器操作已中止并释放文件。若留有保护记录，可继续或恢复；已提交给 Steam 的任务不受影响。" :
                 "操作已取消。" );
            return false;
        }
        catch (Exception error)
        {
            if (!monitoring || error.Message != previousMonitorError)
                Report(error.Message);
            if (monitoring)
                previousMonitorError = error.Message;
            if (showError)
            {
                beforeErrorDialog?.Invoke();
                Alert(error.Message);
            }
            return false;
        }
        finally
        {
            busy = false;
            if (!monitoring)
                TaskProgress.Visibility = Visibility.Collapsed;
            if (ActivityText.Text == "正在处理…")
                ActivityText.Text = "就绪";
            Render();
        }
    }

    // 后台操作通过 Dispatcher 把日志交回界面线程，同时保留有大小上限的本地日志。
    private void Report(string message)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var line = $"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}";
            ActivityText.Text = message;
            if (Log.Text.Length > 80_000)
                Log.Text = Log.Text[40_000..];
            Log.AppendText(line);
            Log.ScrollToEnd();
            logWrite = logWrite.ContinueWith(_ => WriteLog(line), TaskScheduler.Default);
        });
    }

    private void WriteLog(string line)
    {
        try
        {
            Directory.CreateDirectory(installer.Storage);
            var file = Path.Combine(installer.Storage, "operations.log");
            if (File.Exists(file) && new FileInfo(file).Length > 2_000_000)
                File.Move(file, file + ".old", overwrite: true);
            File.AppendAllText(file, line);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void PublishProgress(OperationProgress progress) => Dispatcher.BeginInvoke(() =>
    {
        if (TaskProgress.Visibility != Visibility.Visible)
            return;
        TaskProgress.IsIndeterminate = progress.Total <= 0;
        if (progress.Total > 0)
            TaskProgress.Value = Math.Clamp(100d * progress.Completed / progress.Total, 0, 100);
        ActivityText.Text = progress.Total > 0 ? $"{progress.Phase} · {TaskProgress.Value:F0}%" : progress.Phase;
    });

    private bool Approve(string detail, string title)
    {
        var restart = timer.IsEnabled;
        timer.Stop();
        try
        {
            return MessageBox.Show(this, detail, title, MessageBoxButton.OKCancel, MessageBoxImage.Question,
                MessageBoxResult.Cancel) == MessageBoxResult.OK;
        }
        finally { if (restart) timer.Start(); }
    }

    private void Alert(string error) => MessageBox.Show(this, error, "工坊 Mod 管理器", MessageBoxButton.OK, MessageBoxImage.Information);
}
