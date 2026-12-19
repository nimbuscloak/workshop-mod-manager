using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Win32;

namespace WorkshopModManager;

internal sealed record WorkshopRepairRecord(string Target, string Version, string BackupName, string[] Files,
    DateTime Started, long LogOffset, bool Requested = false, bool Completed = false,
    WorkshopRepairOriginal[]? Originals = null, bool KeepDisplaced = false, bool BeganEmpty = false, bool Restoring = false, bool FreshStart = false);

internal enum SteamAttemptMode { Continue, Refetch }

internal sealed record WorkshopRepairOriginal(string Name, long Bytes, string Sha256);

internal static class WorkshopRepair
{
    private static string ProjectFolder(string storage,ulong id) => Path.Combine(storage,id.ToString(CultureInfo.InvariantCulture));
    private static string Selector(string storage,ulong id) => Path.Combine(ProjectFolder(storage,id),"workshop-repair.active");
    private static string Slot(string storage,ulong id,string key) =>
        Path.Combine(ProjectFolder(storage,id),"repair-attempts",key+".json");

    internal static string Journal(string storage,ulong id)
    {
        var selector=Selector(storage,id);
        if(!File.Exists(selector))return Path.Combine(ProjectFolder(storage,id),"workshop-repair.json");
        using var stream=WorkshopObservation.Open(selector);
        using var reader=new StreamReader(stream);
        if(stream.Length!=32)throw new InvalidDataException("当前校验事务标记无效。");
        var key=reader.ReadToEnd();
        if(!Guid.TryParseExact(key,"N",out _))throw new InvalidDataException("当前校验事务标记无效。");
        return Slot(storage,id,key);
    }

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
        WriteJournal(Journal(storage,id),repair);
    }

    private static void WriteJournal(string path,WorkshopRepairRecord repair)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var stream = new FileStream(path + ".pending", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, repair);
            stream.Flush(flushToDisk: true);
        }
        File.Move(path + ".pending", path, overwrite: true);
    }

    // 把原 VPK 移到同一硬盘的暂存目录。这样 Steam 会重新取得缺失的文件，而中断时还有原件可恢复。
    public static WorkshopRepairRecord Prepare(string storage, WorkshopItem item, DateTime started, long logOffset, CancellationToken cancel = default,Cs2WriteGuard? game=null,Action<int>? moved=null)
    {
        game??=new();
        cancel.ThrowIfCancellationRequested();
        var repair = Read(storage, item.Id);
        if(repair is {Completed:false,Restoring:true})
            throw new InvalidOperationException("上次回写尚未完成。请从「继续恢复校验暂存」恢复，而不是重新获取。");
        if (repair is { Completed: true })
        {
            game.RequireClosed();
            Cleanup(storage, item.Id, repair,cancel);
            cancel.ThrowIfCancellationRequested();
            if (Read(storage, item.Id) != null)
                throw new IOException("上次校验暂存的文件仍在使用，请稍后重试。");
            repair = null;
        }
        var newRepair=repair==null;
        if (repair == null)
        {
            game.RequireClosed();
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
            game.RequireClosed();
            cancel.ThrowIfCancellationRequested();
            Save(storage, item.Id, repair);
        }
        if (!string.Equals(repair.Target, item.Directory, StringComparison.OrdinalIgnoreCase))
            throw new IOException("本机工坊目录已变化。请先恢复之前暂存的文件。");
        if (repair.Requested)
        {
            if(!repair.FreshStart) VerifyStaged(repair,cancel);
            return repair;
        }
        var backup = BackupPath(repair);
        cancel.ThrowIfCancellationRequested();
        game.RequireClosed();
        Directory.CreateDirectory(backup);
        try
        {
            var expected=Originals(repair);
            if(Directory.GetFiles(item.Directory,"*.vpk").Any(p=>!expected.ContainsKey(Path.GetFileName(p))))
                throw new IOException("准备阶段出现清单以外的 VPK；不会把它当作已验证输入。请保留现场并重开本次事务。");
            foreach (var e in expected.Values)
            {
                cancel.ThrowIfCancellationRequested();
                var original = Path.Combine(item.Directory, e.Name);
                var temporary = Path.Combine(backup, e.Name);
                if (File.Exists(temporary))
                {
                    CheckOriginal(temporary,e,cancel:cancel);
                    if(File.Exists(original))
                        throw new IOException($"准备阶段遇到同名外部文件：{e.Name}。恢复前不会覆盖它。");
                }
                else if(!newRepair) CheckOriginal(original,e,writable:true,cancel:cancel);
            }
            var movedCount=0;
            foreach (var e in expected.Values)
            {
                cancel.ThrowIfCancellationRequested();
                var original=Path.Combine(item.Directory,e.Name);
                var temporary=Path.Combine(backup,e.Name);
                if(!File.Exists(temporary))
                {
                    game.RequireClosed();
                    cancel.ThrowIfCancellationRequested();
                    File.Move(original,temporary);
                    moved?.Invoke(++movedCount);
                }
            }
            cancel.ThrowIfCancellationRequested();
            if(!newRepair) VerifyStaged(repair,cancel);
            return repair;
        }
        catch (OperationCanceledException) when(cancel.IsCancellationRequested)
        {
            // The complete journal predates per-file renames; retain it and all original files.
            // Do not retain any handles or start an unnecessary rollback read after a stop.
            throw;
        }
        catch (Exception operationError)
        {
            if(repair.BeganEmpty) throw;
            try { RestoreFiles(storage, item.Id, repair,game); }
            catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException or InvalidDataException)
            { throw new IOException($"未能安全完成暂存或恢复；记录和可用文件均保留。\n{operationError.Message}\n{restoreError.Message}",operationError); }
            throw;
        }
    }

    public static async Task WaitForSteam(string storage, WorkshopItem item, IProgress<string> progress,
        CancellationToken cancel, SteamAttemptMode mode = SteamAttemptMode.Continue,Cs2WriteGuard? game=null)
    {
        var exe = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamExe", null) as string;
        if (exe == null || !File.Exists(exe) || !Path.GetFileName(exe).Equals("steam.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("找不到 Steam 客户端。请先启动 Steam，再重试校验。");
        exe = Path.GetFullPath(exe);
        using var steam = FindSteam(exe);
        var log = Path.Combine(Path.GetDirectoryName(exe)!, "logs", "workshop_log.txt");
        cancel.ThrowIfCancellationRequested();
        game??=new();
        if(Read(storage,item.Id) is not {Requested:true,Completed:false} || mode==SteamAttemptMode.Refetch)
            await game.WaitUntilClosed(progress,cancel).ConfigureAwait(false);
        var repair = Prepare(storage, item, DateTime.Now, LogLength(log),cancel,game);
        await WaitForAttempt(storage,item,repair,log,progress,cancel,mode,() =>
        {
            using var command=SendRequest(exe,item.Id);
        }, () => steam.HasExited,game).ConfigureAwait(false);
    }

    // Continue observes the existing attempt, even after OK. Only an explicit Refetch
    // replaces the log cursor and sends another request; staging always retains its identity.
    internal static async Task WaitForAttempt(string storage,WorkshopItem item,WorkshopRepairRecord repair,
        string log,IProgress<string> progress,CancellationToken cancel,SteamAttemptMode mode,Action request,Func<bool> exited,Cs2WriteGuard? game=null)
    {
        cancel.ThrowIfCancellationRequested();
        if(repair.Restoring) throw new InvalidOperationException("请先继续中断的暂存恢复。");
        if (!repair.Requested || mode == SteamAttemptMode.Refetch)
        {
            game??=new();game.RequireClosed();
            if(repair.FreshStart && Directory.EnumerateFiles(item.Directory,"*.vpk").Any())
                throw new IOException("新请求发出前工坊目录又出现 VPK。不会使用现有内容建立基线；可直接选择「重新开始」。");
            var before = repair;
            repair = repair with { Requested = true, Started = DateTime.Now, LogOffset = LogLength(log) };
            cancel.ThrowIfCancellationRequested();
            Save(storage,item.Id,repair);
            if(cancel.IsCancellationRequested)
            {
                Save(storage,item.Id,before); // no request was dispatched; restore old cursor
                cancel.ThrowIfCancellationRequested();
            }
            try { request(); }
            catch
            {
                if (before.Requested || repair.BeganEmpty || cancel.IsCancellationRequested) Save(storage,item.Id,before);
                else RestoreFiles(storage,item.Id,repair,game,cancel);
                throw;
            }
        }
        progress.Report($"等待 Steam 校验并重新获取工坊项目 {item.Id}…");
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var result = DownloadResult(log,item.Id,repair,cancel);
            if (result == "OK") return;
            if (result != null)
                throw new IOException($"Steam 校验返回：{result}。原 VPK 仍在暂存目录；可选择「从头重新建立基线」，或者恢复暂存。");
            if (exited()) throw new InvalidOperationException("Steam 已退出。原文件仍然暂存，可在启动 Steam 后继续校验。");
            await Task.Delay(1250,cancel).ConfigureAwait(false);
        }
    }

    // Explicit clean restart: only switch the selector after a durable NEW journal exists.
    // Old journals remain in place as archives, including when their files are held open.
    internal static string PreserveAndRestart(string storage,ulong id,SteamLibrary steam,Cs2WriteGuard game,CancellationToken token)
    {
        game.RequireClosed(); token.ThrowIfCancellationRequested();
        var previous=Journal(storage,id); // identify the previous slot only: never open or copy its journal or VPK
        var current=steam.Resolve(id);
        var key=Guid.NewGuid().ToString("N");
        var next=new WorkshopRepairRecord(current.Directory,current.Version,$".workshop-mod-verify-{key}",
            [],DateTime.Now,0,Originals:[],BeganEmpty:true,FreshStart:true);
        if(!steam.ResolveRepair(id,next).Installed)
            throw new InvalidOperationException("当前安装未登记，未启动新的暂存。");
        // Current visible VPKs are untrusted leftovers, not a baseline. Stage them into
        // the new slot only as reversible quarantine, never as input for publication.
        var originals=Directory.GetFiles(current.Directory,"*.vpk").Select(p=>ReadOriginal(p,writable:true,cancel:token)).ToArray();
        if(new DriveInfo(Path.GetPathRoot(current.Directory)!).AvailableFreeSpace<originals.Sum(o=>o.Bytes))
            throw new IOException("空间不足，未启动新的暂存。");
        next=next with {Files=originals.Select(o=>o.Name).ToArray(),Originals=originals,BeganEmpty=originals.Length==0};
        token.ThrowIfCancellationRequested();game.RequireClosed();
        if(!steam.ResolveRepair(id,next).Installed)throw new IOException("Steam 安装在检查期间改变，未启动新的暂存。");
        var path=Slot(storage,id,key);
        var folder=Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        if(File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))throw new IOException("事务目录已重定向，未启动新的暂存。");
        WriteJournal(path,next); // durable before selection, before any workshop file is renamed
        var selector=Selector(storage,id);
        var pending=selector+"."+key+".pending";
        try
        {
            using(var file=new FileStream(pending,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            { file.Write(System.Text.Encoding.ASCII.GetBytes(key)); file.Flush(true); }
            token.ThrowIfCancellationRequested();game.RequireClosed();
            if(!string.Equals(Journal(storage,id),previous,StringComparison.OrdinalIgnoreCase))
                throw new IOException("当前事务已变化，未切换新事务。");
            File.Move(pending,selector,true);
        }
        finally{ try{File.Delete(pending);}catch(IOException){}catch(UnauthorizedAccessException){} }
        return File.Exists(previous)?previous:"";
    }

    private static long LogLength(string log) => File.Exists(log) ? new FileInfo(log).Length : 0;

    internal static Process SendRequest(string exe,ulong id)
    {
        var info=new ProcessStartInfo(exe){UseShellExecute=false,CreateNoWindow=true};
        info.ArgumentList.Add("+workshop_download_item"); info.ArgumentList.Add("730");
        info.ArgumentList.Add(id.ToString(CultureInfo.InvariantCulture));
        return Process.Start(info) ?? throw new IOException("无法向 Steam 发送单项请求。");
    }

    internal static Process FindSteam(string executable)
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

    internal static string? DownloadResult(string log, ulong id, WorkshopRepairRecord repair,CancellationToken cancel=default)
    {
        return repair.Requested ? ReadSteamResult(log,id,repair.Started,repair.LogOffset,cancel) : null;
    }

    internal static string? ReadSteamResult(string log,ulong id,DateTime started,long logOffset,CancellationToken cancel=default)
    {
        try
        {
            using var file = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var minimum = Math.Max(0, file.Length - 512 * 1024);
            file.Position = logOffset <= file.Length ? Math.Max(minimum,logOffset) : minimum;
            using var reader = new StreamReader(file);
            var prefix = FormattableString.Invariant($"[AppID 730] Download item {id} result : ");
            string? result = null;
            var requested = false;
            var request = FormattableString.Invariant($"[AppID 730] Download item {id} requested by app");
            while (reader.ReadLine() is { } line)
            {
                cancel.ThrowIfCancellationRequested();
                if (line.Length <= 22 ||
                    !DateTime.TryParseExact(line.AsSpan(1, 19), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var logged) || logged < started.AddSeconds(-1))
                    continue;
                var message = line.AsSpan(22);
                if (message.TrimEnd().SequenceEqual(request))
                {
                    if(requested) break; // a later independent download belongs to its own attempt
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

    public static void Complete(string storage, ulong id, bool keepDisplaced = false,CancellationToken cancel=default)
    {
        var repair = Read(storage, id) ?? throw new InvalidOperationException("找不到工坊校验记录。");
        repair = repair with { Completed = true, KeepDisplaced = keepDisplaced, Restoring = false };
        Save(storage, id, repair);
        Cleanup(storage, id, repair,cancel);
    }

    internal static WorkshopItem ResolveRestoreTarget(SteamLibrary steam, ulong id, WorkshopRepairRecord record,CancellationToken cancel=default)
    {
        var (item,installed)=steam.ResolveRepair(id,record);
        if(record.BeganEmpty) throw new InvalidOperationException("本次新事务开始时原目录为空，没有可回写的 VPK；旧暂存和保留记录未清理。");
        if (installed) return item;
        if (record.Requested && !record.Restoring) VerifyStaged(record,cancel);
        throw new InvalidOperationException($"Steam 当前未确认原安装，不能回写；{(record.Requested ? "已核对暂存原件" : "暂存可能不完整")}：{PreservedDirectory(record)}。");
    }

    public static void RestoreBackup(string storage, WorkshopItem item,Cs2WriteGuard? game=null,CancellationToken cancel=default,Action<string>? phase=null)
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
        RestoreFiles(storage, item.Id, repair,game,cancel,phase);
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
        if(repair.BeganEmpty && names.Count==0 && repair.Files.Length==0 && repair.Originals is {Length:0})
            return new(StringComparer.OrdinalIgnoreCase);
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

    internal static void RestoreFiles(string storage, ulong id, WorkshopRepairRecord repair,Cs2WriteGuard? game=null,
        CancellationToken cancel=default,Action<string>? phase=null,Action<int>? moved=null)
    {
        game??=new();cancel.ThrowIfCancellationRequested();game.RequireClosed();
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
            cancel.ThrowIfCancellationRequested();
            if(!File.Exists(staged)) { CheckOriginal(target,e,cancel:cancel);continue; }
            CheckOriginal(staged,e,writable:true,cancel:cancel);
            if(File.Exists(target))
            {
                if(File.Exists(previousDownload))throw new IOException($"两个同名外部 VPK 均已保留：{e.Name}。");
                var attributes=File.GetAttributes(target);
                if(attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.ReadOnly))
                    throw new IOException($"当前目标只读或被重定向：{target}");
                using var locked = new FileStream(target,FileMode.Open,FileAccess.Read,FileShare.None);
            }
        }
        cancel.ThrowIfCancellationRequested();
        game.RequireClosed();
        if(!repair.Restoring) Save(storage,id,repair with {Restoring=true});
        var moves=0;
        foreach(var e in expected.Values)
        {
            cancel.ThrowIfCancellationRequested();
            var staged=Path.Combine(backup,e.Name);
            if(!File.Exists(staged))continue;
            var target=Path.Combine(repair.Target,e.Name);
            if(File.Exists(target))
            {
                game.RequireClosed();
                Directory.CreateDirectory(displaced);
                cancel.ThrowIfCancellationRequested();
                File.Move(target,Path.Combine(displaced,e.Name));
                moved?.Invoke(++moves);
            }
            game.RequireClosed();
            cancel.ThrowIfCancellationRequested();
            File.Move(staged,target);
            moved?.Invoke(++moves);
        }
        foreach(var e in expected.Values) CheckOriginal(Path.Combine(repair.Target,e.Name),e,cancel:cancel);
        game.RequireClosed();
        cancel.ThrowIfCancellationRequested();
        phase?.Invoke("正在安全收尾：登记恢复完成，保留被置换文件。");
        Complete(storage,id,keepDisplaced:Directory.Exists(displaced),cancel:cancel);
    }

    public static void Cleanup(string storage, ulong id, WorkshopRepairRecord repair,CancellationToken cancel=default)
    {
        if(!repair.Completed || cancel.IsCancellationRequested)return;
        var backup = BackupPath(repair);
        try
        {
            if(repair.FreshStart && !repair.KeepDisplaced && Directory.Exists(backup))
            {
                // Fresh publication never needs the quarantined prior installation. Keep
                // it together with its completed record instead of deleting or replaying it.
                var journal=Journal(storage,id);
                if(!cancel.IsCancellationRequested) File.Move(journal,journal+".retired");
                return;
            }
            if (Directory.Exists(backup))
            {
                var displaced = Path.Combine(backup, "steam-download");
                if (Directory.Exists(displaced) && File.GetAttributes(displaced).HasFlag(FileAttributes.ReparsePoint))
                    return;
                foreach (var name in FileNames(repair))
                {
                    if(cancel.IsCancellationRequested)return;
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
