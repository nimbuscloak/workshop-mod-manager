using System.Diagnostics;

namespace WorkshopModManager;

// 主程序在这里准备更新文件。独立的 Updater.exe 等待主程序退出后再接管。
internal static class UpdateStage
{
    private const string OwnerFile = "managed-by-workshop-mod-manager";
    private const string Applying = "applying";
    private const string Active = "active";
    private static string PortableStage => Path.Combine(AppContext.BaseDirectory, GitHubUpdates.StageName);
    private static string SetupStage(string data) => Path.Combine(data, "app-update-setup");

    internal static bool IsSetupActive(string data) => new[] { SetupStage(data), PortableStage }
        .Any(stage => File.Exists(Path.Combine(stage, Applying)) ||
            File.Exists(Path.Combine(stage, Active)) &&
            (DateTime.UtcNow - File.GetLastWriteTimeUtc(Path.Combine(stage, Active)) < TimeSpan.FromSeconds(4) ||
             ProcessesNamed(Path.GetFileNameWithoutExtension(GitHubUpdates.HelperName))));

    public static string Create(string data, bool installed)
    {
        var stage = installed ? SetupStage(data) : PortableStage;
        TryClean(stage);
        if (Directory.Exists(stage) || File.Exists(stage))
            throw new IOException($"更新暂存目录仍受保护。请先退出更新器和安装程序再重试；不要删除已有备份。\n{stage}");
        Directory.CreateDirectory(stage);
        using (File.Create(Path.Combine(stage, OwnerFile))) { }
        return stage;
    }

    public static void Prepare(string stage, string file, AvailableUpdate update, bool installed, CancellationToken cancel)
    {
        var program = AppContext.BaseDirectory;
        if (installed)
        {
            var setup = FileVersionInfo.GetVersionInfo(file);
            if (new Version(setup.FileMajorPart, setup.FileMinorPart, setup.FileBuildPart) != update.Version)
                throw new InvalidDataException("安装包版本与发布版本不符。");
        }
        else
        {
            var payload = Path.Combine(stage, "payload");
            GitHubUpdates.ExtractPortable(file, payload, update.Version, cancel);
            File.Delete(file);
            File.Copy(Path.Combine(program, GitHubUpdates.FileList), Path.Combine(stage, "old-files.txt"));
            File.Copy(Path.Combine(payload, GitHubUpdates.FileList), Path.Combine(stage, "new-files.txt"));
        }
        // 临时副本可以独立运行，程序目录中的 Updater.exe 也就能随版本一起替换。
        File.Copy(Path.Combine(program, GitHubUpdates.HelperName), Path.Combine(stage, GitHubUpdates.HelperName));
    }

    public static void Launch(string stage, string action, int pid)
    {
        var info = new ProcessStartInfo(Path.Combine(stage, GitHubUpdates.HelperName))
        {
            UseShellExecute = false,
            WorkingDirectory = stage
        };
        info.ArgumentList.Add(action);
        info.ArgumentList.Add(pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var active = Path.Combine(stage, Active);
        try
        {
            File.WriteAllText(active, "");
            using var process = Process.Start(info) ?? throw new IOException("无法启动更新器。");
        }
        catch
        {
            File.Delete(active);
            throw;
        }
    }

    public static bool ResumeIfInterrupted()
    {
        if (!IsOwned(PortableStage) || !File.Exists(Path.Combine(PortableStage, Applying)))
            return false;
        Launch(PortableStage, "recover", Environment.ProcessId);
        return true;
    }

    public static async Task CleanAfterRestart(string data, Func<bool> idle, CancellationToken stop)
    {
        try
        {
            await Task.Delay(1500, stop);
            if (idle())
            {
                TryClean(PortableStage);
                TryClean(SetupStage(data));
            }
        }
        catch (OperationCanceledException) { }
    }

    // 只清除本程序创建、且更新器没有占用的目录。中断恢复所需的文件继续保留。
    public static void TryClean(string stage)
    {
        try
        {
            if(!IsOwned(stage)||File.Exists(Path.Combine(stage,Applying)))return;
            if(File.Exists(Path.Combine(stage,Active)))
            {
                // Main callers hold the application's singleton lock. Only truly idle pre-apply portable stages qualify.
                QuarantineIdlePortable(stage,DateTime.UtcNow,()=>ProcessesNamed(Path.GetFileNameWithoutExtension(GitHubUpdates.HelperName)));
                return;
            }
            Directory.Delete(stage, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static string? QuarantineIdlePortable(string stage,DateTime nowUtc,Func<bool> helperRunning)
    {
        if(!Path.GetFileName(stage).Equals(GitHubUpdates.StageName,StringComparison.OrdinalIgnoreCase) ||
           !IsOwned(stage)||File.Exists(Path.Combine(stage,Applying)) || Directory.Exists(Path.Combine(stage,"previous")) ||
           File.Exists(Path.Combine(stage,"committed")))return null;
        var active=Path.Combine(stage,Active);
        if(!File.Exists(active)||File.GetAttributes(active).HasFlag(FileAttributes.ReparsePoint)||
           nowUtc-File.GetLastWriteTimeUtc(active)<TimeSpan.FromMinutes(2)||helperRunning())return null;
        // Keep the full directory, including any user data; no application binary is changed.
        var keep=stage+"-未应用-"+Guid.NewGuid().ToString("N");
        Directory.Move(stage,keep);
        return keep;
    }

    private static bool ProcessesNamed(string name)
    {
        var running=Process.GetProcessesByName(name);
        try { return running.Length>0; }
        finally{foreach(var process in running)process.Dispose();}
    }

    private static bool IsOwned(string stage) => Directory.Exists(stage) &&
        (File.GetAttributes(stage) & FileAttributes.ReparsePoint) == 0 && File.Exists(Path.Combine(stage, OwnerFile));
}
