using System.Windows;
namespace WorkshopModManager;

public partial class MainWindow
{
    private async void ShowProtectionInfo(object sender,RoutedEventArgs e)
    {
        var id=CurrentId;
        if(id==0 || !await WaitForScan() || id!=CurrentId)return;
        string summary="";
        // Attach no destructive actions: all information here is advisory and this does not schedule repair.
        if(await Execute(()=>summary=installer.ProtectionDetails(id))&&id==CurrentId) Alert(summary);
    }
}

public sealed partial class Installer
{
    internal string ProtectionDetails(ulong id)
    {
        var report=new System.Text.StringBuilder();
        try
        {
            var state=Read(id);
            var repair=WorkshopRepair.Read(Storage,id);
            if(state.Pending is { } p)
            {
                report.AppendLine("工坊事务写入已暂停。保留暂存和现有文件；不要删除状态记录来解锁。");
                report.AppendLine($"项目目录：{p.Target}\n暂存目录：{p.Stage}\n提交前 SHA-256：{p.Before}\n提交后 SHA-256：{p.After}");
                try
                {
                    if(Path.GetFileName(p.Index)!=p.Index)throw new InvalidDataException("索引文件名非法");
                    report.AppendLine($"当前索引 SHA-256：{IndexId(Path.Combine(p.Target,p.Index))}");
                }
                catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidDataException)
                { report.AppendLine($"当前索引不可读：{error.Message}"); }
                report.AppendLine("退出使用该 VPK 的程序后，恢复到已知提交前/后的完整文件集，再回到管理器等待重新核对。若没法精确恢复，请保留两份文件再作人工核对。");
            }
            if(repair is {Completed:false})
            {
                report.AppendLine($"Steam 校验未收尾 · 目录：{repair.Target}\n暂存：{WorkshopRepair.PreservedDirectory(repair)}");
                if(state.PublishedWorkshopRepair==repair.BackupName) report.AppendLine("新基线已提交。只能确认当前文件和基线一致后完成保护，不得回写旧暂存。");
                else if(repair.Originals==null)report.AppendLine("旧日志没有可核验的原件 SHA-256。不会自动恢复、覆盖或重建；请保留暂存和当前文件供人工核对。");
                else report.AppendLine("退出 Steam 后可尝试恢复暂存；所有原件必须通过验证。缺失、损坏、锁定时不会放行，也不会自动重建。");
            }
            if(state.Baseline is { } basis)
            {
                report.AppendLine($"已登记快照：{basis.Snapshot}\n登记 SHA-256：{basis.IndexId}\n快照实测：{(HasIntactSnapshot(basis)?"一致":"缺失、不可读或不一致")}");
            }
            else report.AppendLine("没有已登记的工坊基线。仅在可靠外部验证后显式确认，或通过应用内 Steam 校验建立；包内容核验不会建立基线。");
            foreach(var previous in state.ArchivedTransactions)report.AppendLine($"跨版本保留的事务：{previous.Version} · {previous.Stage}");
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        { report.AppendLine($"恢复记录不可读：{error.Message}\n保留现有文件和备份，请不要删除记录或重建基线来解锁。"); }
        return report.ToString();
    }
}
