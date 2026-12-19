using System.Diagnostics;
namespace WorkshopModManager;

internal sealed class Cs2WriteGuard(Func<bool?>? probe=null)
{
    private static bool? SystemProbe()
    {
        var games=Process.GetProcessesByName("cs2");
        try { return games.Length>0; } finally { foreach(var game in games) game.Dispose(); }
    }
    internal bool? Running()
    {
        try { return (probe??SystemProbe)(); }
        catch(Exception error) when(error is InvalidOperationException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or NotSupportedException or System.Security.SecurityException)
        { return null; }
    }
    internal async Task WaitUntilClosed(IProgress<string> progress,CancellationToken token)
    {
        if (Running()==false) return;
        progress.Report("重试入口已接受；等待确认 CS2 已关闭。不会强制关闭游戏或写入工坊。");
        do { await Task.Delay(1000,token).ConfigureAwait(false); } while (Running()!=false);
    }
    internal void RequireClosed()
    {
        var status=Running();
        if(status != false) throw new InvalidOperationException(status==true
            ? "CS2 正在运行，本次工坊写入未放行。请正常退出游戏后重试；保护记录和原文件会保留。"
            : "无法确认 CS2 已关闭，本次工坊写入未放行。可查看恢复状态并稍后重试。");
    }
}
