using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32;
namespace WorkshopModManager;

internal static class WorkshopIntegrity
{
    // Steam performs a normal, item-scoped Workshop download/check. An OK and a
    // readable VPK are not byte-for-byte authentication against Valve servers.
    internal static async Task<string> Check(ulong id,SteamLibrary steam, Installer installer,
        IProgress<string> progress, CancellationToken token,bool discoverRegistrationOnly=false)
    {
        var exe=Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam","SteamExe",null) as string;
        if(exe==null || !File.Exists(exe) || !Path.GetFileName(exe).Equals("steam.exe",StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("未找到 Steam 客户端，未发送检查请求。");
        exe=Path.GetFullPath(exe);
        using var current=WorkshopRepair.FindSteam(exe);
        var log=Path.Combine(Path.GetDirectoryName(exe)!,"logs","workshop_log.txt");
        return await CheckCore(id,log,()=>discoverRegistrationOnly?null:WorkshopRepair.Read(installer.Storage,id),
            ()=>{using var command=WorkshopRepair.SendRequest(exe,id);},()=>current.HasExited,
            ()=>discoverRegistrationOnly?steam.Resolve(id).Directory:installer.ObserveWorkshopStructure(steam.Resolve(id),token),
            installer.Game,progress,token).ConfigureAwait(false);
    }

    internal static async Task<string> CheckCore(ulong id,string log,Func<WorkshopRepairRecord?> pending,
        Action request,Func<bool> exited,Func<string> inspect,Cs2WriteGuard game,IProgress<string> progress,CancellationToken token)
    {
        if(id==0) throw new ArgumentException("没有选定工坊项目。");
        token.ThrowIfCancellationRequested();
        // Do not inject a second request into a pending attempt that has no terminal marker yet.
        // Such a request cannot be unambiguously correlated by Steam's text log.
        var rec=pending();
        if(rec is {Completed:false} && (rec.Restoring || !rec.Requested || WorkshopRepair.DownloadResult(log,id,rec,token)==null))
            return "原事务尚没有可确认的单项回执，本入口仅做本地检查；未向 Steam 重复发起请求。"+inspect();
        await game.WaitUntilClosed(progress,token).ConfigureAwait(false);
        game.RequireClosed();token.ThrowIfCancellationRequested();
        var offset=File.Exists(log)?new FileInfo(log).Length:0;
        var issued=DateTime.Now;
        request();progress.Report($"正在独立验证工坊项目 {id}；不会暂存原件或建立基线。");
        while(true)
        {
            token.ThrowIfCancellationRequested();
            var result=WorkshopRepair.ReadSteamResult(log,id,issued,offset,token);
            if(result=="OK")
            {
                token.ThrowIfCancellationRequested();
                return "Steam 单项请求返回 OK。"+inspect();
            }
            if(result!=null) throw new IOException($"独立工坊检查：Steam 返回 {result}。未建立基线，未移动原 VPK。");
            if(exited()) throw new InvalidOperationException("Steam 已退出，独立检查已停止。");
            await Task.Delay(1250,token).ConfigureAwait(false);
        }
    }
}
