using System.Collections.Concurrent;
using System.Windows;

namespace WorkshopModManager;

public partial class MainWindow
{
    // Presence means the last scan resolved exactly one local copy. A true value marks a changed or unreadable VPK.
    private readonly ConcurrentDictionary<ulong, bool> baselineDrift = new();

    private async void ConfirmBaseline(object sender, RoutedEventArgs e)
    {
        var id = CurrentId;
        if (id == 0 || !await WaitForScan() || id != CurrentId)
            return;

        WorkshopRepairRecord? pending=null;
        if(!await Execute(()=>pending=WorkshopRepair.Read(installer.Storage,id)) || id!=CurrentId) return;
        if(pending is {Completed:false})
        {
            ProjectState? stateBefore=null;
            if(!await Execute(()=>stateBefore=installer.Read(id)) || id!=CurrentId) return;
            if(stateBefore!.PublishedWorkshopRepair==pending.BackupName) VerifyWorkshop(sender,e);
            else if(pending.Restoring) RestoreWorkshopBackup(sender,e);
            else RestartFromCurrent(sender,e);
            return;
        }
        if(!await Execute(()=>installer.Game.RequireClosed()) || id!=CurrentId) return;
        WorkshopItem? item = null;
        ProjectState? before = null;
        BaselineCandidate? candidate = null;
        if (!await ExecuteWorkshopAction(stop =>
        {
            stop.ThrowIfCancellationRequested();
            item = steam.Resolve(id);
            before = installer.Read(id);
            if (before.Pending != null)
                throw new InvalidOperationException($"上次工坊事务尚未恢复，不能覆盖基线。请保留暂存文件并查看项目日志。\n{before.Pending.Stage}");
            if (WorkshopRepair.IsPending(installer.Storage, id))
                throw new InvalidOperationException("有未完成的 Steam 校验。请继续校验，或在退出 Steam 后恢复暂存文件。");
            try
            {
                candidate = installer.InspectBaseline(item,stop);
                stop.ThrowIfCancellationRequested();
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"当前工坊文件不能纳入基线。等待外部校验完成后重试，或使用「用 Steam 校验并重建」。\n{error.Message}", error);
            }
        }) || id != CurrentId)
            return;

        var current = item!;
        var state = before!;
        var review = candidate!;
        if (review.ContainsManagedOutput)
        {
            Alert("当前 VPK 仍包含本工具已识别的改装索引或分卷，不能作为基线。\n\n请先通过 Steam 或其他工具完整验证该工坊项目；也可选择「用 Steam 校验并重建」。");
            return;
        }

        var old = state.Baseline;
        var title = old != null ? "确认外部校验后重建基线" : "确认建立工坊基线";
        var previous = old == null ? "" : $"\n\n旧基线索引与记录会保留：\n{old.Snapshot}";
        const string modNotice="\n基线确认成功后，本项目的 Mod 全部显示为未安装，待装卸勾选会清空；导入、标签及 Mod 文件保留，不会自动重装。";
        var summary = "只有在你已用 Steam 或其他可靠工具完整验证并还原此工坊项目，且未再安装 Mod 后，才继续。\n" +
            "管理器已检查索引和引用分卷是否齐全，但不能独立证明文件来自原版；如果不确定，请取消并改用应用内 Steam 校验。\n\n" +
            $"项目 {id} · 版本 {current.Version}\n{review.IndexPath}\n引用分卷：{review.Parts.Length}\n" +
            $"新快照保存到：{installer.SnapshotFolder(id)}{previous}{modNotice}";
        if (!Approve(summary, title))
            return;
        await ExecuteWorkshopAction(stop =>
        {
            installer.EstablishExternallyVerified(current, review,stop);
            baselineDrift[id] = false;
        });
    }
}
