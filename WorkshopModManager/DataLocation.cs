using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace WorkshopModManager;

internal static class DataLocation
{
    internal const string FolderName = "WorkshopModManager";
    internal const string RegistryKey = @"Software\WorkshopModManager";
    internal const string ValueName = "DataRoot";
    private const string PreviousValueName = "PreviousDataRoot";
    internal const string GuideFile = "guide-seen";
    internal static bool Overridden => Environment.GetEnvironmentVariable("WORKSHOP_MOD_DATA") is not null;
    internal static string Default => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), FolderName);
    internal static string Configured
    {
        get
        {
            if (Environment.GetEnvironmentVariable("WORKSHOP_MOD_DATA") is { } fixture) return fixture;
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKey);
            return key?.GetValue(ValueName) as string ?? Default;
        }
    }

    internal static string Active => Overridden ? Path.GetFullPath(Configured) : Normalize(Configured);

    internal static string? Previous
    {
        get
        {
            if (Overridden) return null;
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKey);
            return key?.GetValue(PreviousValueName) as string;
        }
    }

    internal static void Commit(string expected, string destination)
    {
        if (Overridden || !Same(Active, expected))
            throw new IOException("活动数据目录已经变化或由启动环境指定。未切换目录。");
        using var key = Registry.CurrentUser.CreateSubKey(RegistryKey);
        // Publish the current writable root last; a prior-pointer failure never changes the active root.
        key.SetValue(PreviousValueName, expected, RegistryValueKind.String);
        key.SetValue(ValueName, destination, RegistryValueKind.String);
    }

    internal static void ReturnToPrevious(StartupDataReturn verified, string program)
    {
        if (Overridden || !Same(Active, verified.Current) || !Same(Previous, verified.Previous))
            throw new IOException("数据目录配置已经变化。未切换目录。");
        var confirmed = DataTransfer.CheckStartupReturn(verified.Current, verified.Previous, program);
        DataTransfer.ProbeWritable(confirmed.Previous);
        using var key = Registry.CurrentUser.CreateSubKey(RegistryKey);
        // Do not replace the good fallback with the root that just failed startup.
        key.SetValue(ValueName, confirmed.Previous, RegistryValueKind.String);
    }

    internal static string UnderParent(string parent)
    {
        parent = Normalize(parent);
        return Same(Path.GetFileName(parent), FolderName) ? parent : Path.Combine(parent, FolderName);
    }

    internal static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    internal static bool Inside(string root, string path) => Same(root, path) ||
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    internal static bool Overlap(string a, string b) => Inside(a, b) || Inside(b, a);

    internal static string Normalize(string value)
    {
        if (!Path.IsPathFullyQualified(value) || value.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException("请选择本机磁盘上的完整路径，不能使用网络或设备路径。");
        value = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        var root = Path.GetPathRoot(value)!;
        var components = value[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (components.Any(p => p.EndsWith('.') || p.EndsWith(' ') || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new IOException("路径含不支持的字符或目录名。");
        if (new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new IOException("请选择可写的本机磁盘。");
        // Normalize existing DOS short-name ancestors before comparing modern Windows paths.
        var tail = new Stack<string>();
        for (var ancestor = value; ; ancestor = Path.GetDirectoryName(ancestor)!)
        {
            if (Directory.Exists(ancestor) || File.Exists(ancestor))
            {
                var capacity = GetLongPathName(ancestor, null, 0);
                if (capacity == 0 || capacity > 32768)
                    throw new IOException("无法确认磁盘目录的实际名称：" + ancestor);
                var buffer = new StringBuilder((int)capacity);
                if (GetLongPathName(ancestor, buffer, capacity) is 0)
                    throw new IOException("无法读取磁盘目录的实际名称：" + ancestor);
                var actual = buffer.ToString();
                foreach (var part in tail) actual = Path.Combine(actual, part);
                return actual;
            }
            var parent = Path.GetDirectoryName(ancestor);
            if (parent == null) throw new IOException("无法确认磁盘目录：" + ancestor);
            tail.Push(Path.GetFileName(ancestor));
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathName(string shortPath, StringBuilder? longPath, uint capacity);

    internal static void CheckPlain(string path, bool missingAllowed = false)
    {
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
        {
            FileAttributes attrs;
            try { attrs = File.GetAttributes(current); }
            catch (FileNotFoundException) when (missingAllowed || !Same(current, path)) { continue; }
            catch (DirectoryNotFoundException) when (missingAllowed || !Same(current, path)) { continue; }
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new IOException("不能通过链接、挂载点或重定向目录迁移：" + current);
        }
    }

    internal static void CheckDestination(string root, string program)
    {
        if (Same(Path.GetPathRoot(root), root) || Overlap(root, Normalize(program)) ||
            root.Split(Path.DirectorySeparatorChar).Any(p => Same(p, "steamapps")) ||
            Overlap(root, Normalize(Environment.GetFolderPath(Environment.SpecialFolder.Windows))))
            throw new IOException("数据不能放在程序、Windows、Steam 游戏目录内，也不能覆盖这些目录。");
        CheckPlain(root, missingAllowed: true);
        if (File.Exists(root)) throw new IOException("数据位置已有同名文件。");
    }
}

internal enum DataTransferMode { Copy, SwitchOnly }
internal sealed record StartupDataReturn(string Current, string Previous);

internal static class DataTransfer
{
    private sealed record Entry(string Source, string Relative, long Length, DateTime Modified, string? Expected = null);
    private sealed record Record(string Relative, ProjectState State);
    private static readonly string[] RootFiles = ["app-version", "settings.json", "app-updates.json", "operations.log",
        "operations.log.old", "上次升级前的项目记录.zip", DataLocation.GuideFile];
    private static readonly string[] ProjectFiles = ["state.json", "state.json.pending", "workshop-repair.json", "workshop-repair.json.pending", "workshop-repair.active"];
    private static readonly string[] ProjectFolders = ["mods", "VPKMOD", "packages", "mod-revisions", "repair-attempts", "preserved-repairs"];

    internal static void Run(string source, string destination, DataTransferMode mode, string program, Action<string> commit,
        CancellationToken cancel, Action<OperationProgress>? progress = null, Action<string>? afterCopy = null,
        long rate = Installer.AuditBytesPerSecond)
    {
        source = DataLocation.Normalize(source);
        destination = DataLocation.Normalize(destination);
        if (DataLocation.Overlap(source, destination))
            throw new IOException("请选择不同的数据目录；新旧目录不能互相包含。");
        DataLocation.CheckPlain(source);
        DataLocation.CheckDestination(destination, program);
        GuardRecords(source, mode == DataTransferMode.SwitchOnly);
        cancel.ThrowIfCancellationRequested();

        if (mode == DataTransferMode.SwitchOnly)
        {
            // Re-open another recognizable data directory, or create a new empty one, never merge unrelated files.
            if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
            {
                UpgradeRecords.CheckReadableVersion(destination, required: true);
                GuardRecords(destination, true);
            }
            else Directory.CreateDirectory(destination);
            StorageSettings.CheckReadable(destination);
            ProbeWritable(destination);
            cancel.ThrowIfCancellationRequested();
            commit(destination);
            return;
        }

        var targetExists = Directory.Exists(destination);
        if (targetExists && Directory.EnumerateFileSystemEntries(destination).Any())
            throw new IOException("迁移不合并数据。请选择尚不存在或完全空白的目标目录。");

        var settings = StorageSettings.Load(source);
        var ownedSnapshots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        var records = new List<Record>();
        foreach (var name in RootFiles) AddIfPresent(Path.Combine(source, name), name);
        foreach (var path in Projects(source))
        {
            cancel.ThrowIfCancellationRequested();
            var id = Path.GetFileName(path);
            foreach (var name in ProjectFiles) AddIfPresent(Path.Combine(path, name), Path.Combine(id, name));
            foreach (var name in ProjectFolders) Walk(Path.Combine(path, name), Path.Combine(id, name));
            var stateFile = Path.Combine(path, "state.json");
            if (!File.Exists(stateFile)) continue;
            var state = ReadProject(stateFile);
            settings.Resolve(state);
            // Only paths owned by the manager can be rebased; the original import, Steam paths, keys and labels never are.
            string PackagePath(string p)
            {
                if (!TryRelative(source, p, out var old)) return p;
                if (!entries.ContainsKey(old)) throw new IOException("迁移缺少已登记的项目副本：" + p);
                return Path.Combine(destination, old);
            }
            ModPackage Package(ModPackage p) => p with { File = PackagePath(p.File) };
            ModRevision Revision(ModRevision r) => r with { Snapshot = PackagePath(r.Snapshot), Package = Package(r.Package) };
            Installation? InstallationRecord(Installation? i) => i == null ? null : i with { Revisions = i.Revisions?.Select(Revision).ToArray() };
            Pending Transaction(Pending p) => p with { Result = InstallationRecord(p.Result) };
            Baseline Snapshot(Baseline b)
            {
                var snapshot = DataLocation.Normalize(b.Snapshot);
                var leaf = Path.GetFileName(snapshot);
                if (!DataLocation.Same(Path.GetFileName(Path.GetDirectoryName(snapshot)), id) ||
                    !leaf.StartsWith("baseline-", StringComparison.OrdinalIgnoreCase) ||
                    !Path.GetExtension(leaf).Equals(".vpk", StringComparison.OrdinalIgnoreCase) ||
                    !Guid.TryParseExact(Path.GetFileNameWithoutExtension(leaf)[9..], "N", out _) ||
                    b.IndexId.Length != 64 || !b.IndexId.All(Uri.IsHexDigit) ||
                    DataLocation.Overlap(Path.GetDirectoryName(snapshot)!, DataLocation.Normalize(b.Target)))
                    throw new IOException("无法确认此工坊快照属于管理器：" + snapshot);
                // Cached and external originals are never migrated; only owned, independently verified baseline VPKs.
                if (!ownedSnapshots.TryGetValue(snapshot, out var relative))
                {
                    relative = TryRelative(source, snapshot, out var existing)
                        ? existing : Path.Combine("baselines", id, "baseline-" + Guid.NewGuid().ToString("N") + ".vpk");
                    ownedSnapshots.Add(snapshot, relative);
                }
                if (!AddIfPresent(snapshot, relative, b.IndexId))
                    throw new IOException("工坊保护需要的基线快照缺失：" + snapshot);
                return b with { Snapshot = Path.Combine(destination, relative) };
            }
            if (state.Baseline is { } snapshot) state.Baseline = Snapshot(snapshot);
            state.ArchivedBaselines = state.ArchivedBaselines.Select(Snapshot).ToList();
            foreach (var key in state.PackageInfo.Keys.ToArray()) state.PackageInfo[key] = Package(state.PackageInfo[key]);
            state.ModRevisions = state.ModRevisions.Select(Revision).ToList();
            state.Installed = InstallationRecord(state.Installed);
            state.PreviousInstallation = InstallationRecord(state.PreviousInstallation);
            state.ArchivedTransactions = state.ArchivedTransactions.Select(Transaction).ToList();
            records.Add(new(Path.Combine(id, "state.json"), state));
        }
        Walk(Path.Combine(source, "baselines"), "baselines");
        var bytes = entries.Values.Sum(e => e.Length);
        if (new DriveInfo(Path.GetPathRoot(destination)!).AvailableFreeSpace < checked(bytes + 4 * 1024 * 1024))
            throw new IOException("目标磁盘的可用空间不足。需要至少 " + bytes.ToString("N0") + " 字节和记录空间。");

        var parent = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(parent);
        DataLocation.CheckPlain(parent);
        var stage = Path.Combine(parent, ".WorkshopModManager-migration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        var placed = false;
        try
        {
            Installer.PackageIoLane.Wait(cancel);
            try
            {
                long completed = 0;
                foreach (var entry in entries.Values)
                {
                    cancel.ThrowIfCancellationRequested();
                    var to = Path.Combine(stage, entry.Relative);
                    CopyVerified(entry, to, cancel, rate, afterCopy,
                        n => progress?.Invoke(new("复制并核验数据", completed + n, checked(bytes * 2))));
                    completed += checked(entry.Length * 2);
                }
            }
            finally { Installer.PackageIoLane.Release(); }
            foreach (var record in records)
            {
                var path = Path.Combine(stage, record.Relative);
                // State and config are generated, not copied into the mutable original. Validate their persisted bytes as well.
                WriteRecord(path, record.State, cancel);
                _ = ReadProject(path);
            }
            WriteRecord(Path.Combine(stage, "settings.json"),
                new StorageSettings(Path.Combine(destination, "baselines"), Path.Combine(destination, "cache")), cancel);
            StorageSettings.CheckReadable(stage);
            cancel.ThrowIfCancellationRequested();
            DataLocation.CheckDestination(destination, program);
            if (targetExists)
                Directory.Delete(destination, recursive: false); // only the exact preflight-approved empty folder; never recurse
            Directory.Move(stage, destination); // same-volume publish. The old directory remains the active copy until commit.
            placed = true;
            cancel.ThrowIfCancellationRequested();
            commit(destination);
        }
        finally
        {
            // After the final folder exists, leave that verified copy intact if the pointer could not be published.
            if (!placed) TryClean(stage);
        }

        bool AddIfPresent(string path, string relative, string? expected = null)
        {
            cancel.ThrowIfCancellationRequested();
            if (!File.Exists(path))
            {
                if (Directory.Exists(path)) throw new IOException("记录与目录重名：" + path);
                return false;
            }
            DataLocation.CheckPlain(path);
            var stamp = new FileInfo(path);
            if (entries.TryGetValue(relative, out var existing))
            {
                if (!DataLocation.Same(existing.Source, path) || (existing.Expected != null && expected != null &&
                    !DataLocation.Same(existing.Expected, expected)))
                    throw new IOException("迁移计划中有文件冲突：" + relative);
                if (existing.Expected == null && expected != null) entries[relative] = existing with { Expected = expected };
            }
            else entries.Add(relative, new(path, relative, stamp.Length, stamp.LastWriteTimeUtc, expected));
            return true;
        }

        void Walk(string folder, string relative)
        {
            if (!Directory.Exists(folder)) return;
            var stack = new Stack<(string Path, string Relative)>();
            stack.Push((folder, relative));
            while (stack.TryPop(out var node))
            {
                cancel.ThrowIfCancellationRequested();
                DataLocation.CheckPlain(node.Path);
                foreach (var path in Directory.EnumerateFileSystemEntries(node.Path))
                {
                    DataLocation.CheckPlain(path);
                    var rel = Path.Combine(node.Relative, Path.GetFileName(path));
                    if (Directory.Exists(path)) stack.Push((path, rel));
                    else if (!path.EndsWith(".importing", StringComparison.OrdinalIgnoreCase)) AddIfPresent(path, rel);
                }
            }
        }
    }

    internal static void CopyVerified(string source, string destination, CancellationToken cancel, long rate,
        string expected, Action<long>? progress = null)
    {
        DataLocation.CheckPlain(source);
        var info = new FileInfo(source);
        CopyVerified(new Entry(source, destination, info.Length, info.LastWriteTimeUtc, expected), destination, cancel, rate, null, progress);
    }

    private static void CopyVerified(Entry entry, string to, CancellationToken cancel, long rate, Action<string>? afterCopy, Action<long>? progress)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        DataLocation.CheckPlain(Path.GetDirectoryName(to)!);
        DataLocation.CheckPlain(entry.Source);
        string inputDigest;
        using var input = new FileStream(entry.Source, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, FileOptions.SequentialScan);
        if (input.Length != entry.Length || File.GetLastWriteTimeUtc(entry.Source) != entry.Modified)
            throw new IOException("复制期间来源改变：" + entry.Source);
        using (var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072))
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(131072);
            var watch = Stopwatch.StartNew();
            long size = 0;
            try
            {
                for (int n; (n = input.Read(buffer, 0, 131072)) != 0;)
                {
                    cancel.ThrowIfCancellationRequested();
                    sha.AppendData(buffer, 0, n);
                    output.Write(buffer, 0, n);
                    size += n;
                    var delay = TimeSpan.FromSeconds((double)size / rate) - watch.Elapsed;
                    if (delay > TimeSpan.Zero && cancel.WaitHandle.WaitOne(delay)) cancel.ThrowIfCancellationRequested();
                    progress?.Invoke(size);
                }
                if (size != entry.Length) throw new IOException("来源大小已变化：" + entry.Source);
                inputDigest = Convert.ToHexString(sha.GetHashAndReset());
                output.Flush(flushToDisk: true);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        if (entry.Expected != null && !DataLocation.Same(entry.Expected, inputDigest))
            throw new InvalidDataException("保护快照与已登记的 SHA-256 不符：" + entry.Source);
        afterCopy?.Invoke(to);
        using var readBack = File.OpenRead(to);
        if (readBack.Length != entry.Length ||
            Installer.HashForAudit(readBack, cancel, n => progress?.Invoke(entry.Length + n), rate) != inputDigest)
            throw new IOException("目标文件回读校验失败：" + entry.Relative);
        readBack.Close();
        File.SetLastWriteTimeUtc(to, entry.Modified);
    }

    private static void WriteRecord<T>(string path, T value, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, new JsonSerializerOptions { WriteIndented = true });
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(payload);
            stream.Flush(flushToDisk: true);
        }
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(File.ReadAllBytes(path)), SHA256.HashData(payload)))
            throw new IOException("目标记录回读校验失败：" + path);
    }

    private static ProjectState ReadProject(string file)
    {
        DataLocation.CheckPlain(file);
        return JsonSerializer.Deserialize<ProjectState>(File.ReadAllText(file)) ?? throw new InvalidDataException("项目保护记录为空：" + file);
    }

    private static IEnumerable<string> Projects(string root)
    {
        if (Directory.Exists(root))
            foreach (var dir in Directory.EnumerateDirectories(root))
                if (ulong.TryParse(Path.GetFileName(dir), out _))
                {
                    DataLocation.CheckPlain(dir);
                    yield return dir;
                }
    }

    internal static StartupDataReturn CheckStartupReturn(string current, string previous, string program)
    {
        current = DataLocation.Normalize(current);
        previous = DataLocation.Normalize(previous);
        if (DataLocation.Overlap(current, previous) || !Directory.Exists(current) || !Directory.Exists(previous))
            throw new IOException("无法核实两个独立数据目录。已保留当前设置。");
        DataLocation.CheckPlain(current);
        DataLocation.CheckDestination(previous, program);
        UpgradeRecords.CheckReadableVersion(previous, required: true);
        // An old copy might predate more recent install/uninstall work. Never abandon protections.
        GuardRecords(current, switchOnly: true);
        GuardRecords(previous, switchOnly: true);
        StorageSettings.CheckReadable(previous);
        return new(current, previous);
    }

    internal static void ProbeWritable(string destination)
    {
        DataLocation.CheckPlain(destination);
        using var probe = new FileStream(Path.Combine(destination, $".write-test-{Guid.NewGuid():N}"),
            FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    internal static void GuardRecords(string root, bool switchOnly)
    {
        foreach (var dir in Projects(root))
        {
            var id = ulong.Parse(Path.GetFileName(dir));
            if (HasPlainRecord(Path.Combine(dir, "state.json.pending")) || HasPlainRecord(Path.Combine(dir, "workshop-repair.json.pending")))
                throw new IOException($"项目 {id} 有未提交的保护记录；请先在旧数据目录检查恢复状态。");
            if (HasPlainRecord(Path.Combine(dir, "workshop-repair.json")))
            {
                if (WorkshopRepair.Read(root, id) is not { Completed: true })
                    throw new IOException($"项目 {id} 有正在保护的 Steam 工坊事务；请先完成恢复。");
            }
            var path = Path.Combine(dir, "state.json");
            if (!HasPlainRecord(path)) continue;
            var s = ReadProject(path);
            if (s.Pending != null || s.Staging.Count > 0 || s.Cleanup.Count > 0)
                throw new IOException($"项目 {id} 有未完成的安装、暂存或清理；请先完成保护恢复。");
            if (switchOnly && (s.Installed != null || s.PreviousInstallation != null ||
                s.Baseline == null && s.KnownManagedOutputs.Count > 0))
                throw new IOException($"项目 {id} 仍有已装 Mod 或其待确认记录。请迁移数据，或在原目录先卸载 / 恢复。");
        }
    }

    private static bool HasPlainRecord(string path)
    {
        // File.Exists hides permission errors; a record we cannot inspect is not absent.
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("无法安全读取项目保护记录：" + path);
        return true;
    }

    private static bool TryRelative(string source, string path, out string relative)
    {
        relative = "";
        if (!Path.IsPathFullyQualified(path)) return false;
        path = DataLocation.Normalize(path);
        if (!DataLocation.Inside(source, path)) return false;
        relative = Path.GetRelativePath(source, path);
        return true;
    }

    private static void TryClean(string stage)
    {
        try
        {
            DataLocation.CheckPlain(stage);
            var folders = new Stack<string>();
            var order = new Stack<string>();
            folders.Push(stage);
            while (folders.TryPop(out var dir))
            {
                order.Push(dir);
                foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
                {
                    DataLocation.CheckPlain(entry);
                    if (Directory.Exists(entry)) folders.Push(entry);
                    else File.Delete(entry);
                }
            }
            while (order.TryPop(out var dir)) Directory.Delete(dir, recursive: false);
        }
        catch (IOException) { } // An interrupted staging folder is never interpreted as the active root.
        catch (UnauthorizedAccessException) { }
    }
}

