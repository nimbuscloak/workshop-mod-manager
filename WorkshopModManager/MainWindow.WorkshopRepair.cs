using System.Windows;

namespace WorkshopModManager;

public partial class MainWindow
{
    private CancellationTokenSource? ownWorkshopCommand;

    private async Task<bool> ExecuteWorkshopCommand(Func<CancellationToken,Task> action)
    {
        if (busy || applyingUpdate || ownWorkshopCommand!=null) return false;
        using var stop=new CancellationTokenSource(TimeSpan.FromHours(2));
        ownWorkshopCommand=stop;
        CancelWorkshopButton.IsEnabled=true;
        CancelWorkshopButton.Visibility=Visibility.Visible;
        try
        {
            return await ExecuteAsync(()=>Task.Run(()=>action(stop.Token)),
                beforeErrorDialog:()=>{CancelWorkshopButton.Visibility=Visibility.Collapsed;TaskProgress.Visibility=Visibility.Collapsed;});
        }
        finally{ownWorkshopCommand=null;CancelWorkshopButton.Visibility=Visibility.Collapsed;}
    }

    private Task<bool> ExecuteWorkshopAction(Action<CancellationToken> action) =>
        ExecuteWorkshopCommand(token=>{action(token);return Task.CompletedTask;});

    private async void VerifyWorkshop(object sender, RoutedEventArgs e)
    {
        var id = CurrentId;
        if (busy || id == 0) return;
        WorkshopRepairRecord? record=null;
        ProjectState? currentState=null;
        if(!await Execute(()=>{record=WorkshopRepair.Read(installer.Storage,id);currentState=installer.Read(id);}) || id!=CurrentId) return;
        if (record is {Completed:false})
        {
            if (currentState!.PublishedWorkshopRepair==record.BackupName)
                await ExecuteWorkshopAction(stop=>{installer.FinishPublishedWorkshopRepair(CurrentRepairItem(id,record),installer.Read(id),record,stop);});
            else if(record.Restoring) RestoreWorkshopBackup(sender,e);
            else await VerifyBaseline(id,rebuildWithInstalledRecord:true);
            return;
        }
        if (!Approve($"只校验工坊项目 {id}。当前 VPK 会先暂存，由 Steam 重新获取。校验成功前不会清除安装记录；重建后会保留旧基线索引和已导入的 Mod，并清空本项目装卸状态；不会自动安装。\n\n此操作会还原当前工坊文件（包括其中的 Mod）。", "用 Steam 校验并重建基线")) return;
        await VerifyBaseline(id, rebuildWithInstalledRecord: true);
    }

    private WorkshopItem CurrentRepairItem(ulong id,WorkshopRepairRecord record)
    {
        var (item,installed)=steam.ResolveRepair(id,record);
        if (!installed) throw new InvalidOperationException("Steam 尚未登记原版本与目录，未建立基线。原件仍在暂存；可查看保护详情或重新获取。");
        return item;
    }

    private async void RestartFromCurrent(object sender,RoutedEventArgs e)
    {
        var id=CurrentId;if(busy || id==0) return;
        if(!Approve("从头向 Steam 获取当前工坊项目。旧事务和原件保留，不用于新基线；当前目录若有残留只会隔离。成功后本项目的 Mod 标为未安装，不会自动重装。Steam 可能重新下载项目。","从头重新建立基线")) return;
        IProgress<string> progress=new Progress<string>(Report);
        await ExecuteWorkshopCommand(async stop=>
        {
            await installer.Game.WaitUntilClosed(progress,stop).ConfigureAwait(false);
            stop.ThrowIfCancellationRequested();
            if(!steam.ReadInstalled().Any(i=>i.Id==id))
            {
                progress.Report("Steam 尚未登记该项目；先请 Steam 获取安装登记，不改动旧数据。");
                await WorkshopIntegrity.Check(id,steam,installer,progress,stop,discoverRegistrationOnly:true).ConfigureAwait(false);
            }
            var kept=WorkshopRepair.PreserveAndRestart(installer.Storage,id,steam,installer.Game,stop);
            progress.Report(string.IsNullOrEmpty(kept)?"已创建新的独立事务。":"已创建新事务；旧记录只归档："+kept);
            stop.ThrowIfCancellationRequested();
            await VerifyBaselineCore(id,true,SteamAttemptMode.Refetch,progress,stop).ConfigureAwait(false);
        });
    }

    private Task<bool> VerifyBaseline(ulong id, bool rebuildWithInstalledRecord=false,SteamAttemptMode mode=SteamAttemptMode.Continue)
    {
        IProgress<string> progress=new Progress<string>(Report);
        return ExecuteWorkshopCommand(stop=>VerifyBaselineCore(id,rebuildWithInstalledRecord,mode,progress,stop));
    }

    private async Task VerifyBaselineCore(ulong id,bool rebuildWithInstalledRecord,SteamAttemptMode mode,
        IProgress<string> progress,CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var record = WorkshopRepair.Read(installer.Storage,id);
        var state = installer.Read(id);
        if (mode==SteamAttemptMode.Refetch && (record is not {Completed:false} ||
            state.PublishedWorkshopRepair==record.BackupName))
            throw new InvalidOperationException("没有可重新获取的未提交事务。");
        WorkshopItem item;
        if (record is {Completed:false})
        {
            var resolved=steam.ResolveRepair(id,record);
            if (!record.Requested && !resolved.Installed)
                throw new IOException("上次暂存尚未准备完毕，当前安装登记不可确认；保留原件，不移动文件。");
            item=resolved.Recorded;
        }
        else item=steam.Resolve(id);
        if (!rebuildWithInstalledRecord) state=installer.Refresh(item);
        if (state.Pending != null && record is not {FreshStart:true} ||
            state.Installed != null && !rebuildWithInstalledRecord)
            throw new InvalidOperationException("请先还原本程序安装的 Mod，并处理未完成的工坊事务。");
        await WorkshopRepair.WaitForSteam(installer.Storage,item,progress,stop,mode,installer.Game).ConfigureAwait(false);
        stop.ThrowIfCancellationRequested();
        progress.Report("Steam 已完成单项下载，正在读取工坊文件并建立基线…");
        _=CurrentRepairItem(id,WorkshopRepair.Read(installer.Storage,id)
            ?? throw new InvalidOperationException("没有正在进行的 Steam 校验记录。"));
        await installer.Game.WaitUntilClosed(progress,stop).ConfigureAwait(false);
        installer.EstablishAfterSteamRepair(CurrentRepairItem(id,WorkshopRepair.Read(installer.Storage,id)!),stop);
        baselineDrift[id] = false;
    }

    private async void VerifyIntegrityOnly(object sender,RoutedEventArgs e)
    {
        var id=CurrentId;
        if (busy || id==0) return;
        if (!Approve($"只对工坊项目 {id} 执行独立检查：让 Steam 处理该项目，再检查本地 VPK 索引和分卷。不建立基线、不暂存文件；Steam 可能重新下载该项目。","独立验证工坊完整性")) return;
        var progress=new Progress<string>(Report);
        string result="";
        if(await ExecuteWorkshopCommand(async stop=>{result=await WorkshopIntegrity.Check(id,steam,installer,progress,stop).ConfigureAwait(false);}))
            Report(result);
    }

    private void CancelWorkshop(object? sender, RoutedEventArgs? e)
    {
        if(ownWorkshopCommand is not {IsCancellationRequested:false} stop) return;
        CancelWorkshopButton.IsEnabled=false;
        Report("正在中止；若已进入原子提交，将先安全收尾。已交给 Steam 的任务不受影响。");
        stop.Cancel();
    }

    private async void RestoreWorkshopBackup(object sender, RoutedEventArgs e)
    {
        var id = CurrentId;
        if (busy || id == 0) return;
        if (Approve("将校验前暂存的 VPK 放回已确认的原工坊目录。请先退出 Steam，确保它已停止下载。安装身份不明确时只检查保留的原件。","确认恢复暂存文件"))
            await ExecuteWorkshopAction(stop =>
            {
                stop.ThrowIfCancellationRequested();
                var record=WorkshopRepair.Read(installer.Storage,id) ?? throw new InvalidOperationException("没有未完成的校验记录。");
                if (record.Completed) return;
                installer.RestoreWorkshopBackup(WorkshopRepair.ResolveRestoreTarget(steam,id,record,stop),stop);
            });
    }
}
