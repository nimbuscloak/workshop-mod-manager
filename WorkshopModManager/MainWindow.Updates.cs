using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace WorkshopModManager;

// 这里处理程序本身的更新提醒。Steam 工坊项目的版本检查由 MainWindow.xaml.cs 的 Scan 处理。
public partial class MainWindow
{
    private static readonly bool InstalledBuild = File.Exists(Path.Combine(AppContext.BaseDirectory, GitHubUpdates.InstalledMarker));
    private readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromMinutes(30) };
    private readonly CancellationTokenSource updateLifetime = new();
    private CancellationTokenSource? updateDownload;
    private UpdatePreferences updatePreferences = new();
    private AvailableUpdate? availableUpdate;
    private bool checkingUpdate;
    private bool applyingUpdate;
    private string updateStatus = "";

    private void InitializeUpdates()
    {
        try { updatePreferences = UpdatePreferences.Load(installer.Storage); }
        catch (Exception error) { updateStatus = $"无法读取更新设置。{error.Message}"; }
        StoragePanel.UpdateRepository.Text = updatePreferences.Repository;
        StoragePanel.UpdateSourceSaved += SaveUpdateSource;
        StoragePanel.UpdateCheckRequested += async () => await CheckProgramUpdate(true);
        StoragePanel.UpdateDownloadRequested += async () => await DownloadProgramUpdate();
        StoragePanel.UpdateCancelRequested += () => updateDownload?.Cancel();
        StoragePanel.UpdateDeferRequested += () => DeferUpdate(false);
        StoragePanel.UpdateSkipRequested += () => DeferUpdate(true);
        StoragePanel.UpdatePageRequested += OpenUpdatePage;
        updateTimer.Tick += async (_, _) => await CheckProgramUpdate(false);
        RenderUpdates();
    }

    private async void StartUpdates()
    {
        updateTimer.Start();
        _ = UpdateStage.CleanAfterRestart(installer.Storage, () => updateDownload == null && dataTransfer == null, updateLifetime.Token);
        await CheckProgramUpdate(false);
    }

    private void SaveUpdateSource()
    {
        try
        {
            var repository = GitHubUpdates.NormalizeRepository(StoragePanel.UpdateRepository.Text);
            if (!repository.Equals(updatePreferences.Repository, StringComparison.OrdinalIgnoreCase))
            {
                var settings = new UpdatePreferences(repository);
                settings.Save(installer.Storage);
                updatePreferences = settings;
                availableUpdate = null;
            }
            StoragePanel.UpdateRepository.Text = updatePreferences.Repository;
            updateStatus = repository.Length == 0 ? "" : "已保存更新来源。";
            RenderUpdates();
            if (repository.Length != 0)
                _ = CheckProgramUpdate(true);
        }
        catch (Exception error) { StoragePanel.UpdateStatus.Text = error.Message; }
    }

    private async Task CheckProgramUpdate(bool manual)
    {
        if (checkingUpdate || updateDownload != null || updateLifetime.IsCancellationRequested ||
            updatePreferences.Repository.Length == 0)
            return;
        checkingUpdate = true;
        updateStatus = "正在检查程序更新…";
        RenderUpdates();
        try
        {
            availableUpdate = await GitHubUpdates.Check(updatePreferences.Repository, UpgradeRecords.CurrentVersion,
                InstalledBuild, updateLifetime.Token);
            updateStatus = availableUpdate is { } update ? $"已发布 {update.Version.ToString(3)}。" : "当前已是最新正式版。";
        }
        catch (Exception error) when (!updateLifetime.IsCancellationRequested)
        {
            updateStatus = manual ? $"检查更新失败。{error.Message}" : "暂时无法检查程序更新，稍后会重试。";
        }
        catch (Exception) when (updateLifetime.IsCancellationRequested) { }
        finally
        {
            checkingUpdate = false;
            if (!updateLifetime.IsCancellationRequested)
                RenderUpdates();
        }
    }

    private void DeferUpdate(bool skip)
    {
        if (availableUpdate is not { } update)
            return;
        try
        {
            var settings = updatePreferences with
            {
                Skipped = skip ? update.Tag : updatePreferences.Skipped,
                Deferred = skip ? null : update.Tag,
                RemindAfter = skip ? null : DateTimeOffset.UtcNow.AddDays(1)
            };
            settings.Save(installer.Storage);
            updatePreferences = settings;
            updateStatus = skip ? $"已跳过 {update.Version.ToString(3)}。" : "将在一天后再次提醒。";
            RenderUpdates();
        }
        catch (Exception error) { StoragePanel.UpdateStatus.Text = error.Message; }
    }

    private void RenderUpdates()
    {
        var available = availableUpdate;
        var idle = !checkingUpdate && updateDownload == null;
        StoragePanel.UpdateRepository.IsEnabled = idle;
        StoragePanel.SaveUpdateSourceButton.IsEnabled = idle;
        StoragePanel.CheckUpdateButton.IsEnabled = idle && updatePreferences.Repository.Length != 0;
        StoragePanel.UpdateStatus.Text = updateStatus.Length != 0 ? updateStatus :
            "填写发布仓库后，程序将在启动时和运行中检查正式版本。";
        StoragePanel.AvailableUpdatePanel.Visibility = VisibleWhen(available != null);
        StoragePanel.UpdateNotes.Text = available is { Notes.Length: > 0 } ? available.Notes : "此版本没有附带更新说明。";
        StoragePanel.DownloadUpdateButton.IsEnabled = idle;
        StoragePanel.DeferUpdateButton.IsEnabled = idle;
        StoragePanel.SkipUpdateButton.IsEnabled = idle;
        StoragePanel.CancelUpdateButton.Visibility = VisibleWhen(updateDownload != null && !applyingUpdate);
        var remind = available != null && available.Tag != updatePreferences.Skipped &&
            !(available.Tag == updatePreferences.Deferred && updatePreferences.RemindAfter > DateTimeOffset.UtcNow);
        ProgramUpdateButton.Visibility = VisibleWhen(remind);
        if (remind)
            ProgramUpdateButton.Content = $"软件 {available!.Version.ToString(3)} 可更新";
    }

    private void ShowProgramUpdates(object sender, RoutedEventArgs e)
    {
        Navigation.SelectedIndex = (int)Page.Settings;
        StoragePanel.UpdateRepository.BringIntoView();
    }

    private void OpenUpdatePage()
    {
        if (availableUpdate is not { } update)
            return;
        try { Process.Start(new ProcessStartInfo(update.Page.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception error) { StoragePanel.UpdateStatus.Text = error.Message; }
    }

    // 用户确认后下载并校验。准备完成再阻止新的 Mod 操作，等当前操作结束后交给独立更新器。
    private async Task DownloadProgramUpdate()
    {
        if (busy || checkingUpdate || updateDownload != null || availableUpdate is not { } update)
            return;
        var type = InstalledBuild ? "安装版" : "免安装版";
        if (!Approve($"从 GitHub 发布仓库 {updatePreferences.Repository} 下载 {type} {update.Version.ToString(3)}。\n\n" +
            "校验完成后会等待正在进行的 Mod 操作结束，再关闭程序并更新。", "确认下载并更新"))
            return;
        var download = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token);
        updateDownload = download;
        string? stage = null;
        var launched = false;
        try
        {
            updateStatus = "正在准备下载…";
            Report($"开始下载程序更新 {update.Version.ToString(3)}。");
            StoragePanel.UpdateProgress.Visibility = Visibility.Visible;
            StoragePanel.UpdateProgress.Value = 0;
            StoragePanel.UpdateProgress.IsIndeterminate = true;
            RenderUpdates();
            stage = UpdateStage.Create(installer.Storage, InstalledBuild);
            var file = Path.Combine(stage, InstalledBuild ? GitHubUpdates.SetupName : "update.zip");
            var progress = new Progress<int>(percent =>
            {
                if (updateDownload != download)
                    return;
                updateStatus = $"正在下载程序更新 {percent}%";
                StoragePanel.UpdateStatus.Text = updateStatus;
                StoragePanel.UpdateProgress.IsIndeterminate = false;
                StoragePanel.UpdateProgress.Value = percent;
            });
            await GitHubUpdates.Download(update, file, progress, download.Token);
            updateStatus = "下载校验通过，正在准备更新…";
            StoragePanel.UpdateProgress.IsIndeterminate = true;
            Report(updateStatus);
            RenderUpdates();
            await Task.Run(() => UpdateStage.Prepare(stage, file, update, InstalledBuild, download.Token), download.Token);
            download.Token.ThrowIfCancellationRequested();
            applyingUpdate = true;
            if (busy)
            {
                updateStatus = "等待当前 Mod 操作结束…";
                RenderUpdates();
                while (busy)
                    await Task.Delay(100, download.Token);
            }
            UpdateStage.Launch(stage, InstalledBuild ? "installed" : "portable", Environment.ProcessId);
            launched = true;
            Close();
        }
        catch (OperationCanceledException)
        {
            updateStatus = updateLifetime.IsCancellationRequested ? "" : "已取消更新下载。";
            if (updateStatus.Length > 0)
                Report(updateStatus);
        }
        catch (Exception error)
        {
            updateStatus = $"程序更新失败。{error.Message}";
            Report(updateStatus);
        }
        finally
        {
            // 结束前还未交给更新器时，下载方负责清理暂存文件。
            if (!launched && stage != null)
                UpdateStage.TryClean(stage);
            applyingUpdate = false;
            updateDownload = null;
            download.Dispose();
            StoragePanel.UpdateProgress.Visibility = Visibility.Collapsed;
            if (!updateLifetime.IsCancellationRequested)
                RenderUpdates();
        }
    }
}
