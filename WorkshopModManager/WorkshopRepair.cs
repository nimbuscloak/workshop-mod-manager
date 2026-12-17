using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Win32;

namespace WorkshopModManager;

internal sealed record WorkshopRepairRecord(string Target, string Version, string BackupName, string[] Files,
    DateTime Started, long LogOffset, bool Requested = false, bool Completed = false,
    WorkshopRepairOriginal[]? Originals = null, bool KeepDisplaced = false);

internal sealed record WorkshopRepairOriginal(string Name, long Bytes, string Sha256);

internal static class WorkshopRepair
{
    private static string Journal(string storage, ulong id) => Path.Combine(storage, id.ToString(), "workshop-repair.json");

    public static WorkshopRepairRecord? Read(string storage, ulong id)
    {
        var path = Journal(storage, id);
        if (!File.Exists(path))
            return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonSerializer.Deserialize<WorkshopRepairRecord>(stream);
    }

    public static bool IsPending(string storage, ulong id) => Read(storage, id) is { Completed: false };

    private static void Save(string storage, ulong id, WorkshopRepairRecord repair)
    {
        var path = Journal(storage, id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var stream = new FileStream(path + ".pending", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, repair);
            stream.Flush(flushToDisk: true);
        }
        File.Move(path + ".pending", path, overwrite: true);
    }

    // 把原 VPK 移到同一硬盘的暂存目录。这样 Steam 会重新取得缺失的文件，而中断时还有原件可恢复。
    public static WorkshopRepairRecord Prepare(string storage, WorkshopItem item, DateTime started, long logOffset, CancellationToken cancel = default)
    {
        var repair = Read(storage, item.Id);
        if (repair is { Completed: true })
        {
            Cleanup(storage, item.Id, repair);
            if (Read(storage, item.Id) != null)
                throw new IOException("上次校验暂存的文件仍在使用，请稍后重试。");
            repair = null;
        }
        var newRepair=repair==null;
        if (repair == null)
        {
            if (File.GetAttributes(item.Directory).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("工坊项目目录指向其他位置，请先在 Steam 中重新获取项目。");
            var paths = Directory.GetFiles(item.Directory, "*.vpk");
            if (paths.Length == 0) throw new IOException("没有可暂存的现有 VPK；请先让 Steam 取得文件，再核验。");
            var bytes = paths.Sum(path => new FileInfo(path).Length);
            if (new DriveInfo(Path.GetPathRoot(item.Directory)!).AvailableFreeSpace < bytes)
                throw new IOException("工坊所在磁盘空间不足，无法同时保存现有 VPK 和 Steam 下载文件。");
            var originals = paths.Select(path => ReadOriginal(path, writable: true, cancel: cancel)).ToArray();
            cancel.ThrowIfCancellationRequested();
            repair = new(item.Directory, item.Version, $".workshop-mod-verify-{Guid.NewGuid():N}",
                originals.Select(value => value.Name).ToArray(), started, logOffset, Originals: originals);
            Save(storage, item.Id, repair);
        }
        if (!string.Equals(repair.Target, item.Directory, StringComparison.OrdinalIgnoreCase))
            throw new IOException("本机工坊目录已变化。请先恢复之前暂存的文件。");
        if (repair.Requested)
        {
            VerifyStaged(repair,cancel);
            return repair;
        }
        var backup = BackupPath(repair);
        Directory.CreateDirectory(backup);
        try
        {
            var expected=Originals(repair);
            foreach (var e in expected.Values)
            {
                var original = Path.Combine(item.Directory, e.Name);
                var temporary = Path.Combine(backup, e.Name);
                if (File.Exists(temporary))
                {
                    CheckOriginal(temporary,e);
                    if(File.Exists(original))
                        throw new IOException($"准备阶段遇到同名外部文件：{e.Name}。恢复前不会覆盖它。");
                }
                else if(!newRepair) CheckOriginal(original,e,writable:true);
            }
            foreach (var e in expected.Values)
            {
                var original=Path.Combine(item.Directory,e.Name);
                var temporary=Path.Combine(backup,e.Name);
                if(!File.Exists(temporary))File.Move(original,temporary);
            }
            if(!newRepair) VerifyStaged(repair,cancel);
            return repair;
        }
        catch (Exception operationError)
        {
            try { RestoreFiles(storage, item.Id, repair); }
            catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException or InvalidDataException)
            { throw new IOException($"未能安全完成暂存或恢复；记录和可用文件均保留。\n{operationError.Message}\n{restoreError.Message}",operationError); }
            throw;
        }
    }

    public static async Task WaitForSteam(string storage, WorkshopItem item, IProgress<string> progress,
        CancellationToken cancel)
    {
        var exe = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamExe", null) as string;
        if (exe == null || !File.Exists(exe) || !Path.GetFileName(exe).Equals("steam.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("找不到 Steam 客户端。请先启动 Steam，再重试校验。");
        exe = Path.GetFullPath(exe);
        using var steam = FindSteam(exe);
        var log = Path.Combine(Path.GetDirectoryName(exe)!, "logs", "workshop_log.txt");
        cancel.ThrowIfCancellationRequested();
        var repair = Prepare(storage, item, DateTime.Now, LogLength(log),cancel);
        if (DownloadResult(log, item.Id, repair) != "OK")
        {
            cancel.ThrowIfCancellationRequested();
            var wasRequested = repair.Requested;
            repair = repair with { Requested = true, Started = DateTime.Now, LogOffset = LogLength(log) };
            Save(storage, item.Id, repair);
            try
            {
                var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
                info.ArgumentList.Add("+workshop_download_item");
                info.ArgumentList.Add("730");
                info.ArgumentList.Add(item.Id.ToString(CultureInfo.InvariantCulture));
                using var command = Process.Start(info) ?? throw new IOException("无法向 Steam 发送单项下载请求。");
            }
            catch
            {
                if (!wasRequested)
                    RestoreFiles(storage, item.Id, repair);
                throw;
            }
        }
        progress.Report($"等待 Steam 校验并重新获取工坊项目 {item.Id}…");
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var result = DownloadResult(log, item.Id, repair);
            if (result == "OK")
                return;
            if (result != null)
                throw new IOException($"Steam 校验返回：{result}。原 VPK 仍在暂存目录，可重试或恢复。");
            if (steam.HasExited)
                throw new InvalidOperationException("Steam 已退出。原文件仍然暂存，可在启动 Steam 后继续校验。");
            await Task.Delay(1250, cancel).ConfigureAwait(false);
        }
    }

    private static long LogLength(string log) => File.Exists(log) ? new FileInfo(log).Length : 0;

    private static Process FindSteam(string executable)
    {
        Process? match = null;
        foreach (var process in Process.GetProcessesByName("steam"))
        {
            try
            {
                if (match == null && string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase))
                    match = process;
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            finally
            {
                if (process != match)
                    process.Dispose();
            }
        }
        return match ?? throw new InvalidOperationException("请先打开并登录 Steam 客户端，再校验这个工坊项目。");
    }

    internal static string? DownloadResult(string log, ulong id, WorkshopRepairRecord repair)
    {
        if (!repair.Requested)
            return null;
        try
        {
            using var file = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var minimum = Math.Max(0, file.Length - 512 * 1024);
            file.Position = repair.LogOffset <= file.Length ? Math.Max(minimum, repair.LogOffset) : minimum;
            using var reader = new StreamReader(file);
            var prefix = FormattableString.Invariant($"[AppID 730] Download item {id} result : ");
            string? result = null;
            var requested = false;
            var request = FormattableString.Invariant($"[AppID 730] Download item {id} requested by app");
            while (reader.ReadLine() is { } line)
            {
                if (line.Length <= 22 ||
                    !DateTime.TryParseExact(line.AsSpan(1, 19), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var logged) || logged < repair.Started.AddSeconds(-1))
                    continue;
                var message = line.AsSpan(22);
                if (message.TrimEnd().SequenceEqual(request))
                {
                    requested = true;
                    result = null;
                }
                else if (requested && message.StartsWith(prefix, StringComparison.Ordinal))
                    result = message[prefix.Length..].Trim().ToString();
            }
            return result;
        }
        catch (IOException) { return null; }
    }

    public static void Complete(string storage, ulong id, bool keepDisplaced = false)
    {
        var repair = Read(storage, id) ?? throw new InvalidOperationException("找不到工坊校验记录。");
        repair = repair with { Completed = true, KeepDisplaced = keepDisplaced };
        Save(storage, id, repair);
        Cleanup(storage, id, repair);
    }

    public static void RestoreBackup(string storage, WorkshopItem item)
    {
        var repair = Read(storage, item.Id);
        if (repair is not { Completed: false })
            return;
        var steam = Process.GetProcessesByName("steam");
        foreach (var process in steam)
            process.Dispose();
        if (steam.Length > 0)
            throw new InvalidOperationException("请先完全退出 Steam，以免它同时写入工坊文件。");
        if (repair.Version != item.Version || !string.Equals(repair.Target, item.Directory, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Steam 已更改工坊版本或目录。旧文件仍然保存在：\n{BackupPath(repair)}\n请继续校验当前版本。");
        RestoreFiles(storage, item.Id, repair);
    }

    internal static string PreservedDirectory(WorkshopRepairRecord repair) => BackupPath(repair);
    internal static void VerifyStaged(WorkshopRepairRecord repair,CancellationToken cancel=default)
    {
        var backup=BackupPath(repair);
        foreach(var expected in Originals(repair).Values)
            CheckOriginal(Path.Combine(backup,expected.Name),expected,cancel:cancel);
    }

    private static Dictionary<string,WorkshopRepairOriginal> Originals(WorkshopRepairRecord repair)
    {
        var names=FileNames(repair).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if(repair.Originals == null || repair.Originals.Length==0 ||
            repair.Originals.Length!=repair.Files.Length || names.Count!=repair.Files.Length ||
            repair.Originals.Any(x => x == null || !names.Contains(x.Name) || x.Bytes<0 || x.Sha256?.Length!=64 || !x.Sha256.All(Uri.IsHexDigit)) ||
            repair.Originals.Select(x=>x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=repair.Originals.Length)
            throw new InvalidDataException("没有可验证的旧 VPK 清单；请保留暂存，不能仅凭同名文件判断恢复成功。");
        return repair.Originals.ToDictionary(x=>x.Name,StringComparer.OrdinalIgnoreCase);
    }

    private static WorkshopRepairOriginal ReadOriginal(string file,bool writable=false,CancellationToken cancel=default)
    {
        var att=File.GetAttributes(file);
        if(att.HasFlag(FileAttributes.ReparsePoint) || att.HasFlag(FileAttributes.Directory))
            throw new IOException($"工坊 VPK 不是直接文件：{file}");
        if(writable && att.HasFlag(FileAttributes.ReadOnly))
            throw new IOException($"工坊 VPK 只读：{file}");
        using var read=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read,131072,FileOptions.SequentialScan);
        return new(Path.GetFileName(file),read.Length,Installer.HashForAudit(read,cancel,null,32L*1024*1024));
    }

    private static void CheckOriginal(string file,WorkshopRepairOriginal expected,bool writable=false,CancellationToken cancel=default)
    {
        if(!File.Exists(file))throw new IOException($"预期旧 VPK 缺失：{file}。请保留暂存和恢复记录。");
        var actual=ReadOriginal(file,writable,cancel);
        if(actual.Bytes!=expected.Bytes || !actual.Sha256.Equals(expected.Sha256,StringComparison.OrdinalIgnoreCase))
            throw new IOException($"旧 VPK 长度或 SHA-256 不匹配：{file}。未解锁写入或新建基线。");
    }

    internal static void RestoreFiles(string storage, ulong id, WorkshopRepairRecord repair)
    {
        var backup = BackupPath(repair);
        if(File.GetAttributes(repair.Target).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("工坊目录指向其他位置，不能恢复。");
        var displaced = Path.Combine(backup, "steam-download");
        if (Directory.Exists(displaced) && File.GetAttributes(displaced).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("旧下载的暂存目录指向其他位置。");
        var expected=Originals(repair);
        // Preflight all files before moving any. A missing backup is safe only if its exact original is already back at target.
        foreach(var e in expected.Values)
        {
            var staged=Path.Combine(backup,e.Name);
            var target=Path.Combine(repair.Target,e.Name);
            var previousDownload=Path.Combine(displaced,e.Name);
            if(!File.Exists(staged)) { CheckOriginal(target,e);continue; }
            CheckOriginal(staged,e,writable:true);
            if(File.Exists(target))
            {
                if(File.Exists(previousDownload))throw new IOException($"两个同名外部 VPK 均已保留：{e.Name}。");
                var attributes=File.GetAttributes(target);
                if(attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.ReadOnly))
                    throw new IOException($"当前目标只读或被重定向：{target}");
                using var locked = new FileStream(target,FileMode.Open,FileAccess.Read,FileShare.None);
            }
        }
        foreach(var e in expected.Values)
        {
            var staged=Path.Combine(backup,e.Name);
            if(!File.Exists(staged))continue;
            var target=Path.Combine(repair.Target,e.Name);
            if(File.Exists(target))
            {
                Directory.CreateDirectory(displaced);
                File.Move(target,Path.Combine(displaced,e.Name));
            }
            File.Move(staged,target);
        }
        foreach(var e in expected.Values) CheckOriginal(Path.Combine(repair.Target,e.Name),e);
        Complete(storage,id,keepDisplaced:Directory.Exists(displaced));
    }

    public static void Cleanup(string storage, ulong id, WorkshopRepairRecord repair)
    {
        if(!repair.Completed)return;
        var backup = BackupPath(repair);
        try
        {
            if (Directory.Exists(backup))
            {
                var displaced = Path.Combine(backup, "steam-download");
                if (Directory.Exists(displaced) && File.GetAttributes(displaced).HasFlag(FileAttributes.ReparsePoint))
                    return;
                foreach (var name in FileNames(repair))
                {
                    File.Delete(Path.Combine(backup, name));
                    if (!repair.KeepDisplaced && Directory.Exists(displaced))
                        File.Delete(Path.Combine(displaced, name));
                }
                if (!repair.KeepDisplaced && Directory.Exists(displaced))
                    Directory.Delete(displaced);
                if (!repair.KeepDisplaced)Directory.Delete(backup);
            }
            File.Delete(Journal(storage, id));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static IEnumerable<string> FileNames(WorkshopRepairRecord repair)
    {
        if (repair.Files.Any(name => Path.GetFileName(name) != name ||
            !name.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("工坊校验暂存清单异常。");
        return repair.Files;
    }

    private static string BackupPath(WorkshopRepairRecord repair)
    {
        const string prefix = ".workshop-mod-verify-";
        if (!repair.BackupName.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(repair.BackupName[prefix.Length..], "N", out _))
            throw new InvalidDataException("工坊校验暂存目录异常。");
        var path = Path.Combine(Path.GetDirectoryName(repair.Target)!, repair.BackupName);
        if (Directory.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("工坊校验暂存目录指向其他位置。");
        return path;
    }
}
