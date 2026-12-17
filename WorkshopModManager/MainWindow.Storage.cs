using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace WorkshopModManager;

public partial class MainWindow
{
    private CancellationTokenSource? dataTransfer;

    private async Task PickDataRoot()
    {
        if (DataLocation.Overridden || !await WaitForScan()) return;
        var dialog = new OpenFolderDialog
        {
            Title = "选择数据目录的上一级文件夹",
            InitialDirectory = Path.GetDirectoryName(installer.Storage) ?? installer.Storage
        };
        var wasRunning = timer.IsEnabled;
        timer.Stop();
        try
        {
            if (dialog.ShowDialog(this) == true)
            {
                string target;
                try { target = DataLocation.UnderParent(dialog.FolderName); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { Alert(error.Message); return; }
                if (await ChangeDataRoot(target)) return;
            }
        }
        finally { if (wasRunning && IsLoaded) timer.Start(); }
    }

    private async Task<bool> ChangeDataRoot(string destination)
    {
        if (DataLocation.Overridden || !await WaitForScan() || applyingUpdate || updateDownload != null || checkingUpdate)
            return false;
        try
        {
            destination = DataLocation.Normalize(destination);
            if (DataLocation.Same(installer.Storage, destination)) { Alert("选择的就是当前数据目录。"); return false; }
            DataLocation.CheckDestination(destination, AppContext.BaseDirectory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { Alert(error.Message); return false; }
        var window = PlainDialog("更改数据目录", 630);
        var panel = (StackPanel)window.Content;
        panel.Children.Add(DialogText($"当前：{installer.Storage}\n新位置：{destination}"));
        panel.Children.Add(DialogText("迁移会复制并回读校验项目记录、包、设置和工坊基线快照。旧数据原地保留；缓存可再生成，不复制 Steam、外部原件或缓存。仅切换不会复制项目数据；旧项目有已安装的 Mod 或未结束的保护时不可用。"));
        var buttons = new WrapPanel();
        panel.Children.Add(buttons);
        DataTransferMode? mode = null;
        Add("迁移现有数据", DataTransferMode.Copy);
        Add("仅切换（旧数据保留）", DataTransferMode.SwitchOnly);
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true });
        if (ShowModal(window) != true || mode == null) return false;

        var old = installer.Storage;
        var wasRunning = timer.IsEnabled;
        timer.Stop();
        if (UpdateStage.IsSetupActive(old))
        {
            if (wasRunning) timer.Start();
            Alert("程序更新仍在暂存。请先完成或取消更新再迁移。");
            return false;
        }
        using var cancel = new CancellationTokenSource();
        dataTransfer = cancel;
        CancelStorageButton.Visibility = Visibility.Visible;
        try
        {
            // Serialize with any final log from a completed scan before copying this directory.
            var success = await ExecuteAsync(async () =>
            {
                await logWrite;
                await Task.Run(() => DataTransfer.Run(old, destination, mode.Value, AppContext.BaseDirectory,
                    target => DataLocation.Commit(old, target), cancel.Token, PublishProgress));
            });
            if (!success) return false;
            Alert($"下次打开程序将使用：\n{destination}\n\n旧数据没有删除。程序现在会关闭，请重新打开。");
            Close();
            return true;
        }
        finally
        {
            dataTransfer = null;
            CancelStorageButton.Visibility = Visibility.Collapsed;
            if (wasRunning && IsLoaded) timer.Start();
        }

        void Add(string label, DataTransferMode value)
        {
            var button = new Button { Content = label, Margin = new Thickness(0, 0, 8, 0) };
            button.Click += (_, _) => { mode = value; window.DialogResult = true; };
            buttons.Children.Add(button);
        }
    }

    private async Task SetAdvancedFolders(StorageSettings settings)
    {
        if (!await WaitForScan()) return;
        try
        {
            settings = new(DataLocation.Normalize(settings.Baselines), DataLocation.Normalize(settings.Cache));
            if (DataLocation.Same(settings.Baselines, installer.Locations.Baselines) &&
                DataLocation.Same(settings.Cache, installer.Locations.Cache)) return;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { Alert(error.Message); return; }
        var dialog = PlainDialog("应用高级存储位置", 640);
        var panel = (StackPanel)dialog.Content;
        panel.Children.Add(DialogText($"基线：{settings.Baselines}\n解码缓存：{settings.Cache}"));
        panel.Children.Add(DialogText("可以复制并回读核验已登记基线，保留原件；也可以只改变新快照的位置，继续使用原来的已登记基线。解码缓存可重建，不迁移；旧缓存留在原地。"));
        var buttons = new WrapPanel();
        panel.Children.Add(buttons);
        var migrate = false;
        Add("迁移现有基线", true);
        Add("仅用于新快照", false);
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true });
        if (ShowModal(dialog) != true) return;
        using var cancel = new CancellationTokenSource();
        dataTransfer = cancel;
        CancelStorageButton.Visibility = Visibility.Visible;
        try
        {
            if (await Execute(() => installer.ChangeAuxiliaryFolders(settings, migrate, cancel.Token)))
            {
                StoragePanel.UseInstaller(installer);
                displayFiles = new();
                Render();
                Report(migrate ? "基线位置已更新，原件仍保留。" : "仅更改新快照和缓存的存储位置。");
            }
        }
        finally
        {
            dataTransfer = null;
            CancelStorageButton.Visibility = Visibility.Collapsed;
        }
        void Add(string text, bool copy)
        {
            var button = new Button { Content = text, Margin = new Thickness(0, 0, 8, 0) };
            button.Click += (_, _) => { migrate = copy; dialog.DialogResult = true; };
            buttons.Children.Add(button);
        }
    }

    private void CancelStorage(object sender, RoutedEventArgs e) => dataTransfer?.Cancel();

    private async void ArrangeMods(object sender, RoutedEventArgs e)
    {
        var id = CurrentId;
        if (id == 0 || !await WaitForScan() || id != CurrentId) return;
        if (!Approve($"把已有独立 SHA-256 登记的 Mod 副本整理到：\n{installer.ProjectModDirectory(id)}\n\n同名不会覆盖。没有独立登记的旧包保留在原处；不改变包文件字节、不重建基线、不改工坊，也不删除旧文件。",
            "整理旧 Mod")) return;
        using var cancel = new CancellationTokenSource();
        dataTransfer = cancel;
        CancelStorageButton.Visibility = Visibility.Visible;
        try
        {
            if (await Execute(() =>
            {
                var result = installer.FlattenProjectMods(id, cancel.Token);
                Report($"已整理 {result.Copied} 份；{result.Skipped} 份没有独立摘要，继续使用旧路径。");
            }))
            {
                displayFiles = new();
                Render();
            }
        }
        finally
        {
            dataTransfer = null;
            CancelStorageButton.Visibility = Visibility.Collapsed;
        }
    }

    private Window PlainDialog(string title, double width) => new()
    {
        Owner = this, Title = title, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        Width = width, SizeToContent = SizeToContent.Height, FontFamily = (FontFamily)FindResource("AppTextFont"),
        FontSize = 13, ResizeMode = ResizeMode.NoResize, Content = new StackPanel { Margin = new Thickness(18) }
    };

    private static TextBlock DialogText(string text) =>
        new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };

    private void ShowGuide(object sender, RoutedEventArgs e)
    {
        var guide = PlainDialog("入门指南", 560);
        var panel = (StackPanel)guide.Content;
        panel.Children.Add(DialogText("1. 在顶部选择工坊项目，再从「Mod 管理」导入 VPKMOD。原文件会留在原处。"));
        panel.Children.Add(DialogText("2. 勾选后可批量安装或卸载；要操作一个 Mod，请点选它并使用右侧详情中的按钮。"));
        panel.Children.Add(DialogText("3. 「检查外部变更」只读核验。如果不能安装，先到「基线与恢复」看原因。"));
        panel.Children.Add(DialogText("数据目录可在「设置」里更改；需要时可在「帮助 / 关于」重开这份指南。"));
        var close = new Button { Content = "关闭指南", IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(close);
        ShowModal(guide); // Does not inspect or modify any project.
        RememberGuide();
    }

    private void DismissGuide(object sender, RoutedEventArgs e) => RememberGuide();
    private void RememberGuide()
    {
        GuideBanner.Visibility = Visibility.Collapsed;
        try { File.WriteAllText(Path.Combine(installer.Storage, DataLocation.GuideFile), "1"); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

