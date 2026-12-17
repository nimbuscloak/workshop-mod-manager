using System.Windows;

namespace WorkshopModManager;

public partial class MainWindow
{
    private CancellationTokenSource? workshopVerification;

    private async void VerifyWorkshop(object sender, RoutedEventArgs e)
    {
        var id = CurrentId;
        if (busy || id == 0)
            return;
        if(WorkshopRepair.Read(installer.Storage,id) is {Completed:false} published &&
           installer.Read(id).PublishedWorkshopRepair==published.BackupName)
        {
            await Execute(()=>installer.FinishPublishedWorkshopRepair(steam.Resolve(id),installer.Read(id),published));
            return;
        }
        if (!Approve($"只校验工坊项目 {id}。当前 VPK 会先暂存，由 Steam 重新获取。校验成功前不会清除安装记录；重建后会保留旧基线索引和已导入的 Mod。\n\n此操作会还原当前工坊文件（包括其中的 Mod）。", "用 Steam 校验并重建基线"))
            return;
        await VerifyBaseline(id, rebuildWithInstalledRecord: true);
    }

    private async Task<bool> VerifyBaseline(ulong id, bool rebuildWithInstalledRecord = false)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromHours(2));
        workshopVerification = cancel;
        CancelWorkshopButton.Visibility = Visibility.Visible;
        try
        {
            IProgress<string> progress = new Progress<string>(Report);
            return await ExecuteAsync(() => Task.Run(async () =>
            {
                var item = steam.Resolve(id);
                var state = rebuildWithInstalledRecord ? installer.Read(id) : installer.Refresh(item);
                if (state.Pending != null || state.Installed != null && !rebuildWithInstalledRecord)
                    throw new InvalidOperationException("请先还原本程序安装的 Mod，并处理未完成的工坊事务。");
                await WorkshopRepair.WaitForSteam(installer.Storage, item, progress, cancel.Token).ConfigureAwait(false);
                cancel.Token.ThrowIfCancellationRequested();
                progress.Report("Steam 已完成单项下载，正在读取工坊文件并建立基线…");
                var current = steam.Resolve(id);
                if (!string.Equals(item.Directory, current.Directory, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("工坊目录在校验期间变化。原文件仍放在暂存目录。");
                installer.EstablishAfterSteamRepair(current,cancel.Token);
                baselineDrift[id] = false;
            }));
        }
        finally
        {
            workshopVerification = null;
            CancelWorkshopButton.Visibility = Visibility.Collapsed;
        }
    }

    private void CancelWorkshop(object sender, RoutedEventArgs e) => workshopVerification?.Cancel();

    private async void RestoreWorkshopBackup(object sender, RoutedEventArgs e)
    {
        var id = CurrentId;
        if (busy || id == 0)
            return;
        if (Approve("将校验前暂存的 VPK 放回原工坊目录。请先退出 Steam，确保它已停止下载。", "确认恢复暂存文件"))
            await Execute(() => installer.RestoreWorkshopBackup(steam.Resolve(id)));
    }
}
