using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WorkshopModManager;

// 记录分卷的文件名、大小和修改时间，用于识别外部改动以及安全清理本工具写入的文件。
public sealed record FileStamp(string Name, long Bytes, DateTime Modified)
{
    public static FileStamp Read(string path)
    {
        var info = new FileInfo(path);
        return new(info.Name, info.Length, info.LastWriteTimeUtc);
    }

    public bool Matches(string folder)
    {
        var path = Path.Combine(folder, Name);
        return File.Exists(path) && Read(path) == this;
    }
}

// 分卷 VPK 的基线保存原索引和原始分卷清单。单文件 VPK 的基线保存完整文件。
public sealed record Baseline(string Version, string Target, string Index, string Snapshot, string IndexId, FileStamp[] Parts);
public sealed record Installation(string Version, string IndexId, FileStamp[] Parts, string[] Mods,
    ModRevision[]? Revisions = null);
// 提交前保存索引的旧标识和新标识。中断后可用磁盘上的索引判断进行到了哪一步。
public sealed record Pending(string Version, string Target, string Stage, string Index, string Before, string After,
    FileStamp[] NewParts, FileStamp[] RetiredParts, Installation? Result, string? ReplacedMod = null);
public sealed record StagingFolder(string Target, string Path);
public sealed record OperationProgress(string Phase, long Completed = 0, long Total = 0);

// 每个工坊项目保存一份 state.json。Mod 的导入记录、批量勾选和实际安装分别记录。
public sealed partial class ProjectState
{
    public string? ObservedVersion { get; set; }
    public string? ObservedDirectory { get; set; }
    public Baseline? Baseline { get; set; }
    public Installation? Installed { get; set; }
    public Installation? PreviousInstallation { get; set; }
    public Pending? Pending { get; set; }
    public string? PublishedWorkshopRepair { get; set; }
    public List<Pending> ArchivedTransactions { get; set; } = [];
    public List<StagingFolder> Staging { get; set; } = [];
    public List<FileStamp> Cleanup { get; set; } = [];
    public List<string> Imported { get; set; } = [];
    public List<string> Selected { get; set; } = [];
    public List<ModRevision> ModRevisions { get; set; } = [];
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, ModPackage> PackageInfo { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, ModFileBaseline> ModBaselines { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, string[]> ModTags { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, bool> TagWarnings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ProjectTag>? TagDefinitions { get; set; }
    public bool AutoInstall { get; set; }
    public string[]? LastAppliedMods { get; set; }
}

public sealed partial class Installer(string storage, Func<ulong, WorkshopItem> resolve, Action<string> report, Func<bool?>? cs2Running = null)
{
    internal Cs2WriteGuard Game { get; } = new(cs2Running);
    private readonly ProjectModFiles modFiles = new(Path.GetFullPath(storage));
    public string Storage { get; } = Path.GetFullPath(storage);
    public Action<OperationProgress>? Progress { get; set; }
    public StorageSettings Locations { get; private set; } = StorageSettings.Load(Path.GetFullPath(storage));

    public void SetLocations(StorageSettings settings)
    {
        var normalized = new StorageSettings(StorageSettings.NormalizeFolder(settings.Baselines),
            StorageSettings.NormalizeFolder(settings.Cache)) { SnapshotAliases = settings.SnapshotAliases ?? Locations.SnapshotAliases };
        normalized.Save(Storage);
        Locations = normalized;
    }

    public string SnapshotFolder(ulong id) => StorageSettings.ProjectFolder(Locations.Baselines, id);

    public ProjectState Read(ulong id)
    {
        var file = StatePath(id);
        var state = File.Exists(file)
            ? JsonSerializer.Deserialize<ProjectState>(File.ReadAllText(file)) ?? throw new InvalidDataException("项目记录为空。")
            : new ProjectState();
        Locations.Resolve(state);
        return state;
    }

    // 先写完整的临时文件并刷新到磁盘，再替换项目记录，避免中途中断留下半份 JSON。
    public void Save(ulong id, ProjectState state)
    {
        var file = StatePath(id);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temporary = file + ".pending";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, state, new JsonSerializerOptions { WriteIndented = true });
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, file, overwrite: true);
    }

    // 启动扫描和定时扫描共用此入口。先恢复未完成的提交，再核对 Steam 的本地版本和目录。
    public ProjectState Refresh(WorkshopItem item)
    {
        var state = Read(item.Id);
        if (Game.Running()!=false) return state;
        if (WorkshopRepair.Read(Storage, item.Id) is { } repair)
        {
            if (!repair.Completed)
            {
                if(!FinishPublishedWorkshopRepair(item,state,repair))return state;
            }
            else WorkshopRepair.Cleanup(Storage, item.Id, repair);
        }
        if (state.Pending != null)
            state = Recover(item, state);
        if (state.Staging.Count > 0)
        {
            var removed = state.Staging.RemoveAll(folder => Game.Running()==false && DeleteStage(folder.Target, folder.Path));
            if (removed > 0)
                Save(item.Id, state);
        }
        if (state.ObservedVersion == item.Version && SamePath(state.ObservedDirectory, item.Directory))
        {
            if (state.Cleanup.Count > 0 && state.Baseline != null && SamePath(state.Baseline.Target, item.Directory))
                RetryCleanup(item, state);
            return state;
        }
        if (state.ObservedVersion != null)
            report($"工坊 {item.Id} 的本地版本已更新或安装目录已迁移。请确认新基线。");
        if (state.ObservedDirectory is { } previousTarget)
        {
            RememberManagedOutput(state, previousTarget, state.Installed);
            RememberManagedOutput(state, previousTarget, state.PreviousInstallation);
        }
        state.ObservedVersion = item.Version;
        if (SamePath(state.ObservedDirectory, item.Directory) && state.Installed != null)
        {
            state.PreviousInstallation = state.Installed;
            state.Cleanup.AddRange(state.Installed.Parts);
        }
        else if (!SamePath(state.ObservedDirectory, item.Directory))
        {
            state.PreviousInstallation = null;
            state.Cleanup.Clear();
        }
        state.ObservedDirectory = item.Directory;
        // 已安装记录属于旧版本。已有基线仍带着原版本号，后续装卸会验证它能否用于当前版本。
        state.Installed = null;
        Save(item.Id, state);
        if (state.Cleanup.Count > 0 && state.Baseline != null && SamePath(state.Baseline.Target, item.Directory))
            RetryCleanup(item, state);
        return state;
    }

    public static string FindIndex(WorkshopItem item)
    {
        var preferred = Path.Combine(item.Directory, $"{item.Id}_dir.vpk");
        if (File.Exists(preferred))
            return preferred;
        var indexes = Directory.GetFiles(item.Directory, "*_dir.vpk");
        if (indexes.Length == 1)
            return indexes[0];
        if (indexes.Length == 0)
        {
            var monolithic = Directory.GetFiles(item.Directory, "*.vpk");
            if (monolithic.Length == 1)
                return monolithic[0];
        }
        throw new InvalidOperationException("工坊目录需要有一个明确的 VPK 或分卷索引。");
    }

    // 界面取得用户确认后调用。复制期间再次核对版本、索引和分卷，确认快照与读取时的状态一致。
    // 界面据此区分普通建立和主动替换已有基线。只有手动入口可以确认替换。
    private static bool HasBaselineFor(WorkshopItem item, ProjectState state) => state.Baseline is { } baseline &&
        baseline.Version == item.Version && SamePath(baseline.Target, item.Directory) && File.Exists(baseline.Snapshot);

    public void Establish(WorkshopItem item, bool replaceExisting = false) => Establish(item, replaceExisting, false);

    internal void EstablishAfterSteamRepair(WorkshopItem item, CancellationToken cancel = default)
    {
        Game.RequireClosed();
        var repair=WorkshopRepair.Read(Storage,item.Id) ?? throw new InvalidOperationException("没有 Steam 校验记录。");
        var state=Read(item.Id);
        if(FinishPublishedWorkshopRepair(item,state,repair,cancel))return;
        if(!repair.FreshStart) WorkshopRepair.VerifyStaged(repair,cancel);
        cancel.ThrowIfCancellationRequested();
        Establish(item, replaceExisting: true, steamRepairCompleted: true,cancel:cancel);
        try { FinishPublishedWorkshopRepair(item,Read(item.Id),repair,cancel); }
        catch(OperationCanceledException) when(cancel.IsCancellationRequested)
        { report("基线已登记；已中止后续暂存核对，保护记录与原件保留待收尾。"); }
    }

    internal bool FinishPublishedWorkshopRepair(WorkshopItem item,ProjectState state,WorkshopRepairRecord repair,CancellationToken cancel=default)
    {
        if(state.PublishedWorkshopRepair!=repair.BackupName)return false;
        if(!SamePath(repair.Target,item.Directory) || state.Baseline is not { } basis ||
           basis.Version!=item.Version || !SamePath(basis.Target,item.Directory) || !HasIntactSnapshot(basis,cancel) ||
           IndexId(Path.Combine(item.Directory,basis.Index),cancel:cancel)!=basis.IndexId ||
           basis.Parts.Any(part=>!part.Matches(item.Directory)))
            throw new InvalidDataException("新基线已登记，但当前工坊或快照不一致。保留旧备份，不能回写或继续清理。");
        cancel.ThrowIfCancellationRequested();
        Game.RequireClosed();
        report("正在安全收尾：登记校验完成并清理已确认的暂存。");
        WorkshopRepair.Complete(Storage,item.Id,cancel:cancel);
        return true;
    }

    internal void RestoreWorkshopBackup(WorkshopItem item,CancellationToken cancel=default)
    {
        var repair=WorkshopRepair.Read(Storage,item.Id);
        if(repair!=null && Read(item.Id).PublishedWorkshopRepair==repair.BackupName)
            throw new InvalidOperationException("新基线已经提交，不允许把旧暂存回写。请保留备份并查看恢复详情。");
        Game.RequireClosed();
        WorkshopRepair.RestoreBackup(Storage,item,Game,cancel,report);
    }

    private void Establish(WorkshopItem item, bool replaceExisting, bool steamRepairCompleted,
        BaselineCandidate? externallyVerified = null,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        Game.RequireClosed();
        AssertVersion(item);
        var adoption = steamRepairCompleted || externallyVerified != null;
        if (!steamRepairCompleted && WorkshopRepair.IsPending(Storage, item.Id))
            throw new InvalidOperationException("该工坊项目有未完成的 Steam 校验，请继续校验或恢复暂存文件。");
        // Do not run the mutating periodic refresh from baseline preparation. The
        // previous install/queue remains durable until a clean replacement is saved.
        var state = Read(item.Id);
        var freshRestart=steamRepairCompleted && WorkshopRepair.Read(Storage,item.Id) is {FreshStart:true};
        if (state.Pending != null && !freshRestart || state.Installed != null && !adoption)
            throw new InvalidOperationException("请先处理未完成的安装，或者进入已校验文件的基线重建流程。");

        var candidate = ReadBaselineCandidate(item, state,cancel);
        if (externallyVerified != null && !SameCandidate(externallyVerified, candidate))
            throw new InvalidOperationException("工坊文件在确认后发生变化。请重新检查，不会覆盖旧基线。");
        if (candidate.ContainsManagedOutput)
            throw new InvalidOperationException("当前文件仍包含本工具的改装索引或分卷，不能当作干净基线。请完整验证后重试。");
        if(freshRestart && state.Pending is { } prior)
        {
            // Include the pending result in rejection of overlays above. After a
            // clean check, preserve its recovery evidence but never replay it.
            RememberManagedOutput(state,prior.Target,prior.Result);
            state.ArchivedTransactions.Add(prior);
            state.Staging.RemoveAll(folder=>SamePath(folder.Path,prior.Stage));
        }
        if (!replaceExisting && HasBaselineFor(item, state) &&
            (state.Baseline!.IndexId != candidate.IndexId || !SameParts(state.Baseline.Parts, candidate.Parts)))
            throw new InvalidOperationException("当前工坊文件和基线不一致，原有基线已保留。请先验证工坊项目后再显式重建。");
        var preserved=state.ArchivedTransactions.Where(t=>SamePath(t.Target,item.Directory))
            .Select(t=>t.Stage).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (Directory.EnumerateDirectories(item.Directory, ".workshop-mod-*").Any(path=>!preserved.Contains(path)))
            throw new InvalidOperationException("工坊目录中仍有其他事务的暂存目录。请保留暂存文件并查看项目日志。");

        Game.RequireClosed();
        cancel.ThrowIfCancellationRequested();
        var folder = SnapshotFolder(item.Id);
        Directory.CreateDirectory(folder);
        EnsureSpace(folder, new FileInfo(candidate.IndexPath).Length);
        var snapshot = Path.Combine(folder, $"baseline-{Guid.NewGuid():N}.vpk");
        var saved = false;
        try
        {
            CopyAndFlush(candidate.IndexPath, snapshot, "保存工坊基线",cancel);
            AssertVersion(item);
            if (IndexId(candidate.IndexPath,cancel:cancel) != candidate.IndexId || IndexId(snapshot,cancel:cancel) != candidate.IndexId ||
                candidate.Parts.Any(part => !part.Matches(item.Directory)))
                throw new InvalidOperationException("保存基线时工坊文件发生变化。请等待校验完成，再重新确认。");

            var previous = state.Baseline;
            var replacement = new Baseline(item.Version, item.Directory, Path.GetFileName(candidate.IndexPath),
                snapshot, candidate.IndexId, candidate.Parts);
            var samePrevious = previous != null && SameBaseline(previous, replacement);
            var reusePrevious = adoption && !freshRestart && samePrevious && HasIntactSnapshot(previous!,cancel);
            state.Baseline = reusePrevious ? previous : replacement;
            var preservePrevious = previous != null && !reusePrevious && (adoption || !samePrevious);
            if (preservePrevious)
                state.ArchivedBaselines.Add(previous!);
            var oldTarget = state.ObservedDirectory ?? previous?.Target ?? item.Directory;
            RememberManagedOutput(state, oldTarget, state.Installed);
            RememberManagedOutput(state, oldTarget, state.PreviousInstallation);
            // Publish the new baseline and its empty install/selection state in
            // the same state.json rename. History, package files and the catalogue stay.
            state.ObservedVersion = item.Version;
            state.ObservedDirectory = item.Directory;
            state.Installed = null;
            state.PreviousInstallation = null;
            state.Pending = null;
            state.LastAppliedMods = [];
            state.Selected.Clear();
            if (steamRepairCompleted)
            {
                state.Cleanup.Clear();
                state.PublishedWorkshopRepair=WorkshopRepair.Read(Storage,item.Id)?.BackupName
                   ?? throw new InvalidDataException("校验记录已消失，未提交新基线。");
            }
            Game.RequireClosed();
            cancel.ThrowIfCancellationRequested();
            report("正在安全收尾：原子登记新基线。");
            Save(item.Id, state);
            saved = true;
            if (reusePrevious)
                TryDelete(snapshot);
            else if (preservePrevious)
                report($"已保存旧基线索引：{previous!.Snapshot}");
            else
                DeleteOldSnapshot(item.Id, previous?.Snapshot);
            report($"工坊基线已建立：{new FileInfo(state.Baseline!.Snapshot).Length:N0} 字节，引用 {candidate.Parts.Length} 个分卷。");
            // Ordinary adoption no longer calls Refresh before committing. Retain
            // its eligible shard cleanup, but only after the baseline is durable.
            if(!steamRepairCompleted && state.Cleanup.Count>0 && !cancel.IsCancellationRequested)
                try { RetryCleanup(item,state); }
                catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
                { report($"新基线已确认；过期分卷清理将稍后重试：{error.Message}"); }
        }
        catch
        {
            if (!saved)
                TryDelete(snapshot);
            throw;
        }
    }

    public void RelocateBaseline(ulong id)
    {
        var state = Read(id);
        var original = state.Baseline ?? throw new InvalidOperationException("这个项目没有已保存的基线。");
        if (state.Pending != null)
            throw new InvalidOperationException("请先完成待恢复的工坊事务。");
        var folder = SnapshotFolder(id);
        if (SamePath(folder, Path.GetDirectoryName(original.Snapshot)))
            return;
        Directory.CreateDirectory(folder);
        EnsureSpace(folder, new FileInfo(original.Snapshot).Length);
        var target = Path.Combine(folder, $"baseline-{Guid.NewGuid():N}.vpk");
        try
        {
            CopyAndFlush(original.Snapshot, target, "迁移工坊基线");
            if (IndexId(target) != original.IndexId)
                throw new InvalidDataException("快照复制校验失败。");
            state.Baseline = original with { Snapshot = target };
            Save(id, state);
        }
        catch
        {
            TryDelete(target);
            throw;
        }
        DeleteOldSnapshot(id, original.Snapshot);
        report($"基线已移动 · {target}");
    }

    private void DeleteOldSnapshot(ulong id, string? path)
    {
        if (path == null || !File.Exists(path))
            return;
        var fileName = Path.GetFileNameWithoutExtension(path);
        if (Path.GetFileName(Path.GetDirectoryName(path)) != id.ToString() ||
            !fileName.StartsWith("baseline-", StringComparison.Ordinal) || !Guid.TryParseExact(fileName[9..], "N", out _) ||
            !Path.GetExtension(path).Equals(".vpk", StringComparison.OrdinalIgnoreCase))
            return;
        if (!TryDelete(path))
            report($"旧快照仍被占用 · {path}");
    }

    // 导入生成一份项目内完整文件及其 Mod 基线；原文件仅是来源说明。
    public void Import(WorkshopItem item, IReadOnlyList<string> files, bool selectImported = true)
    {
        var state = Read(item.Id);
        if (state.Pending != null)
            throw new InvalidOperationException("请先完成待恢复的工坊事务。");
        var mods = files.Select(path => ModPackage.Read(path)).ToList();
        foreach (var mod in mods)
            if (!mod.WorkshopIds.Contains(item.Id))
                throw new InvalidOperationException($"{Path.GetFileName(mod.File)} 的目标是 {string.Join(", ", mod.WorkshopIds)}，当前项目是 {item.Id}。");
        long completed = 0;
        var total = mods.Sum(mod => mod.Size);
        EnsureSpace(ProjectModDirectory(item.Id), total);
        var meter = Stopwatch.StartNew();
        var created = new List<(string Key, string Path)>();
        Progress?.Invoke(new("复制 Mod", 0, total));
        try
        {
            foreach (var mod in mods)
            {
                var existing = state.Imported.FirstOrDefault(key => SamePath(key, mod.File) ||
                    SamePath(ModCatalog.Info(state, key)?.OriginalFile, mod.File) || SamePath(ModCatalog.Source(state, key), mod.File));
                if (existing != null)
                {
                    var baseline = GetModBaseline(item.Id, state, existing);
                    if (baseline == null || !HasModBaseline(item.Id, state, existing) || !SamePath(ModVersions.Identify(mod.File), baseline.Fingerprint))
                        throw new InvalidOperationException($"{Path.GetFileName(mod.File)} 已导入。若文件已变化，请右键重建 Mod 基线。");
                    completed += mod.Size;
                    Progress?.Invoke(new("复制 Mod", completed, total));
                    continue;
                }
                var key = mod.File;
                var before = completed;
                report($"正在复制 {Path.GetFileName(mod.File)}");
                var copy = modFiles.CopyInto(item.Id, key, mod, progress: bytes =>
                {
                    completed += bytes;
                    if (meter.ElapsedMilliseconds >= 120)
                    {
                        Progress?.Invoke(new("复制 Mod", completed, total));
                        meter.Restart();
                    }
                });
                if (copy.Created)
                    created.Add((key, copy.Package.File));
                state.Imported.Add(key);
                if (selectImported && !state.Selected.Contains(key, StringComparer.OrdinalIgnoreCase))
                    state.Selected.Add(key);
                state.PackageInfo[key] = copy.Package;
                state.ModBaselines[key] = copy.Baseline;
                completed = before + mod.Size;
                Progress?.Invoke(new("复制 Mod", completed, total));
            }
            Save(item.Id, state);
        }
        catch
        {
            var saved = Read(item.Id);
            foreach (var (key, path) in created)
                modFiles.ReleaseIfUnused(item.Id, key, path, saved);
            throw;
        }
        report($"已处理 {mods.Count} 个 Mod 文件。");
    }

    public ContentDetails DescribeBaseline(ulong id)
    {
        var state = Read(id);
        var basis = state.Baseline ?? throw new InvalidOperationException("这个项目还没有基线。");
        var status = basis.Version == state.ObservedVersion && SamePath(basis.Target, state.ObservedDirectory)
            ? "匹配当前工坊版本" : "旧版快照，等候建立当前版本基线";
        var rows = new List<ContentRow>();
        var snapshot = new FileInfo(basis.Snapshot);
        if (snapshot.Exists)
        {
            rows.Add(new("快照", snapshot.Name, $"{snapshot.Length:N0} 字节"));
            var index = new Vpk(basis.Snapshot);
            rows.AddRange(index.Entries.Values.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .Select(entry => new ContentRow("原始资源", entry.Name, $"{entry.Size:N0} 字节")));
        }
        else
            status = "快照文件缺失";
        rows.InsertRange(snapshot.Exists ? 1 : 0, basis.Parts.Select(part =>
            new ContentRow("原始分卷", part.Name, $"{part.Bytes:N0} 字节")));
        return new($"工坊 {id}   ·   版本 {basis.Version}   ·   {status}\n快照 {basis.Snapshot}\n工坊 {basis.Target}",
            snapshot.DirectoryName!, rows);
    }

    public ContentDetails DescribeMod(WorkshopItem item, string key)
    {
        return DescribeMod(item.Id, key, Refresh(item));
    }

    // 查看源包和已保存的快照走本地记录，Steam 项目暂时不可用时仍可查阅。
    public ContentDetails DescribeLocalMod(ulong id, string key) => DescribeMod(id, key, Read(id));

    private ContentDetails DescribeMod(ulong id, string key, ProjectState state)
    {
        var active = FindRevision(state.Installed?.Revisions, key);
        var path = FindProjectModFile(id, state, key);
        var baseline = GetModBaseline(id, state, key);
        var showingInstalled = path == null || baseline == null || !File.Exists(path);
        if (showingInstalled)
        {
            if (active == null || modFiles.InstalledDigest(id, key, active) is not { } digest)
                throw new FileNotFoundException("没有可用的项目 Mod 文件，请先重建 Mod 基线。");
            path = active.Snapshot;
            baseline = new(digest, active.Package.Size);
        }
        using var verified = modFiles.OpenVerified(id, path!, baseline!.Fingerprint, baseline.Size);
        var mod = ModPackage.Read(path!);
        var cacheRoot = StorageSettings.ProjectFolder(Locations.Cache, id);
        EnsureSpace(cacheRoot, mod.InnerLength);
        var stage = NewStage(id, state, cacheRoot);
        try
        {
            var inner = Path.Combine(stage, "inspect.vpk");
            var readProgress = StreamProgress("读取包内资源", mod.InnerLength);
            ModPackage.Read(path!, inner, readProgress);
            var basis = state.Baseline;
            var baselineEntries = basis != null && basis.Version == state.ObservedVersion && File.Exists(basis.Snapshot) &&
                SamePath(basis.Target, state.ObservedDirectory) ? new Vpk(basis.Snapshot).Entries : null;
            var rows = new Vpk(inner).Entries.Values.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .Select(entry =>
                {
                    if (entry.Name.EndsWith(".patch", StringComparison.OrdinalIgnoreCase))
                        return new ContentRow("补丁", entry.Name, PatchEngine.DescribeTarget(entry));
                    var kind = baselineEntries == null ? "资源" : baselineEntries.ContainsKey(entry.Name) ? "覆盖" : "新增";
                    return new ContentRow(kind, entry.Name, $"{entry.Size:N0} 字节");
                }).ToArray();
            var comparison = baselineEntries == null ? "建立工坊基线后可查看新增和覆盖项。" : $"与工坊版本 {state.ObservedVersion} 的基线比对。";
            var author = mod.AuthorSteamId == 0 ? mod.Author : $"{mod.Author}（Steam ID {mod.AuthorSteamId}）";
            var reading = showingInstalled ? "已安装版本" : "项目 Mod 文件";
            var fingerprint = baseline.Fingerprint;
            var cover = mod.HasCover == false ? null : new CoverFile(path!, mod.Size, mod.Modified, fingerprint);
            return new($"{mod.Name}   ·   作者 {author}   ·   类型 {mod.Type}   ·   {mod.Size:N0} 字节\n" +
                $"CS2 · 工坊目标 {string.Join(", ", mod.WorkshopIds)}\n{reading} · 版次 {ModVersions.Short(fingerprint)}\n{path}\n{comparison}",
                Path.GetDirectoryName(mod.File)!, rows, mod.File, cover);
        }
        finally { ReleaseStage(id, stage, cacheRoot); }
    }

    public void Install(WorkshopItem item) => ChangeMods(item, Read(item.Id).Selected);

    // 单个装卸、批量安装和更新都从这里进入。先算出最终要保留的 Mod，再基于同一份工坊基线生成索引。
    public void ChangeMods(WorkshopItem item, IReadOnlyList<string> requested, bool remove = false,
        bool update = false, bool allowLegacyRebuild = false)
    {
        Game.RequireClosed();
        var total = Stopwatch.StartNew();
        AssertVersion(item);
        if (WorkshopRepair.IsPending(Storage, item.Id))
            throw new InvalidOperationException("请先完成 Steam 校验，或恢复暂存的工坊文件。");
        var state = Refresh(item);
        var basis = RequireBaseline(item, state);
        if (requested.Count == 0)
            throw new InvalidOperationException("请先勾选要安装的包。");
        // 卸载被移除项不解码其包；已有安装仍可从工坊基线安全撤销。
        if (remove)
            foreach (var key in requested.Where(key => (state.Installed?.Mods ?? []).Contains(key, StringComparer.OrdinalIgnoreCase)))
            {
                var installed = FindRevision(state.Installed?.Revisions, key);
                if (!HasModBaseline(item.Id, state, key) || installed == null ||
                    !SamePath(GetModBaseline(item.Id, state, key)?.Fingerprint, modFiles.InstalledDigest(item.Id, key, installed)))
                    report($"当前 Mod 文件与已安装版次不同或缺失；将用工坊基线卸载 {ModCatalog.Label(state, key)}。");
            }
        var desired = ModCatalog.Apply(state, requested, remove);
        if (desired.Length == 0)
        {
            Restore(item);
            return;
        }
        var force = update ? requested.ToHashSet(StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);
        var legacy = ModCatalog.LegacyMods(state, desired, force);
        if (legacy.Length > 0 && !allowLegacyRebuild)
            throw new InvalidOperationException("旧版安装没有保留 Mod 基线。请确认使用源包建立快照后再继续。");
        force.UnionWith(legacy);
        if (force.Count == 0 && desired.SequenceEqual(state.Installed?.Mods ?? [], StringComparer.OrdinalIgnoreCase))
        {
            report("已安装的 Mod 无变化。");
            return;
        }
        // 保留项使用之前实际装过的项目文件，新安装才使用当前 Mod 基线。
        var ordered = new List<ModRevision>(desired.Length);
        foreach (var key in desired)
        {
            var installed = FindRevision(state.Installed?.Revisions, key);
            if (!force.Contains(key) && installed != null)
            {
                var fingerprint = modFiles.InstalledDigest(item.Id, key, installed);
                if (fingerprint == null || !File.Exists(installed.Snapshot))
                    throw new InvalidDataException($"无法核对已安装的 Mod：{ModCatalog.Label(state, key)}。请先单独卸载该项，或还原项目。");
                ordered.Add(installed with { Fingerprint = fingerprint });
                continue;
            }
            if (GetModBaseline(item.Id, state, key) is not { } packageBaseline || !HasModBaseline(item.Id, state, key))
                throw new InvalidDataException($"请先重建 Mod 基线：{ModCatalog.Label(state, key)}。");
            var package = ModCatalog.Info(state, key)!;
            ordered.Add(new(key, package.File, package, packageBaseline.Fingerprint, package.Modified));
        }
        var indexFile = Path.Combine(item.Directory, basis.Index);
        var originalIndex = IndexId(indexFile);
        var current = new Vpk(indexFile);
        var baseline = new Vpk(basis.Snapshot, item.Directory, current.Prefix);
        var mods = ordered.Select(revision => revision.Package).ToArray();
        foreach (var mod in mods)
            if (!mod.WorkshopIds.Contains(item.Id))
                throw new InvalidOperationException($"包的工坊目标已变化：{mod.File}");
        var decodedBytes = mods.Sum(mod => mod.InnerLength);
        var snapshotBytes = new FileInfo(basis.Snapshot).Length;
        var cacheRoot = StorageSettings.ProjectFolder(Locations.Cache, item.Id);
        var outputBytes = checked(decodedBytes + snapshotBytes);
        var diskNeeds = new[] { (Path: item.Directory, Bytes: outputBytes), (Path: cacheRoot, Bytes: decodedBytes) };
        // 解码缓存与待提交文件可能在同一块盘。按盘合计后再检查空间。
        foreach (var disk in diskNeeds.GroupBy(need => Path.GetPathRoot(need.Path), StringComparer.OrdinalIgnoreCase))
            EnsureSpace(disk.First().Path, disk.Sum(need => need.Bytes));
        var stage = NewStage(item, state);
        string? cache = null;
        try
        {
            cache = NewStage(item, state, cacheRoot);
            var timer = Stopwatch.StartNew();
            // overlay 是最终索引中的全部条目，changes 只记录 Mod 新增或改写的条目。
            var overlay = new Dictionary<string, VpkEntry>(baseline.Entries, StringComparer.OrdinalIgnoreCase);
            var changes = new Dictionary<string, VpkEntry>(StringComparer.OrdinalIgnoreCase);
            var patchFiles = new List<VpkEntry>();
            var progressTimer = Stopwatch.StartNew();
            long decodedSoFar = 0;
            Progress?.Invoke(new("解码 Mod 包", 0, decodedBytes));
            for (var i = 0; i < ordered.Count; i++)
            {
                var revision = ordered[i];
                var mod = revision.Package;
                report($"读取 {i + 1}/{ordered.Count} · {mod.Name}");
                var inner = Path.Combine(cache, $"input-{i}.vpk");
                // 先核对大小，再对要解码的文件计算一次摘要；持有锁直至解码完成。
                using var verified = modFiles.OpenVerified(item.Id, revision.Snapshot, revision.Fingerprint!, mod.Size);
                var decoded = ModPackage.Read(revision.Snapshot, inner, bytes =>
                {
                    decodedSoFar += bytes;
                    if (progressTimer.ElapsedMilliseconds >= 120)
                    {
                        Progress?.Invoke(new("解码 Mod 包", decodedSoFar, decodedBytes));
                        progressTimer.Restart();
                    }
                });
                if (mod.Size != decoded.Size || mod.InnerLength != decoded.InnerLength)
                    throw new InvalidDataException($"项目 Mod 的大小或内部长度不符：{mod.File}");
                foreach (var entry in new Vpk(inner).Entries.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (entry.Archive != Vpk.Inline)
                        throw new InvalidDataException($"VPKMOD 内层 VPK 依赖外部分卷：{entry.Name}");
                    if (entry.Name.EndsWith(".patch", StringComparison.OrdinalIgnoreCase))
                    {
                        patchFiles.Add(entry);
                        continue;
                    }
                    if (!changes.TryAdd(entry.Name, entry))
                        throw new InvalidOperationException($"两个 Mod 同时提供文件：{entry.Name}");
                    overlay[entry.Name] = entry;
                }
            }
            report($"解码完成 · 输入 {mods.Sum(mod => mod.Size):N0} 字节，内层 {mods.Sum(mod => mod.InnerLength):N0} 字节 · {timer.Elapsed.TotalSeconds:F1} 秒");
            timer.Restart();
            // 先收齐各包直接提供的资源，再应用补丁，让补丁能找到刚加入的目标资源。
            Progress?.Invoke(new("应用资源补丁"));
            foreach (var patch in patchFiles)
            {
                report($"应用补丁 · {patch.Name}");
                PatchEngine.Apply(patch, cache, overlay, changes);
            }
            report($"补丁 {patchFiles.Count} 份 · {timer.Elapsed.TotalSeconds:F1} 秒");
            timer.Restart();
            Progress?.Invoke(new("写入工坊分卷和索引"));
            var single = !basis.Index.EndsWith("_dir.vpk", StringComparison.OrdinalIgnoreCase);
            var nextParts = single ? [] : WriteChanges(stage, item.Directory, current, state.Installed, changes, overlay);
            var output = Path.Combine(stage, basis.Index);
            Vpk.WriteIndex(output, overlay.Values, baseline, flatten: single);
            var after = IndexId(output);
            // 提交前用同一读取器回读生成的索引，核对目录条目和分卷位置。
            var reread = new Vpk(output);
            if (reread.Entries.Count != overlay.Count || !single && overlay.Values.Any(expected =>
                !reread.Entries.TryGetValue(expected.Name, out var actual) ||
                actual.Archive != expected.Archive || actual.Offset != expected.Offset ||
                actual.Size != expected.Size || actual.Crc != expected.Crc))
                throw new InvalidDataException("回读 VPK 时发现目录条目不符。");
            var referenced = reread.Entries.Values.Select(entry=>entry.Archive).Distinct()
                .Select(number=>Vpk.PartName(current.Prefix,number)).ToHashSet(StringComparer.Ordinal);
            var retained = (state.Installed?.Parts ?? []).Where(part => referenced.Contains(part.Name)).ToArray();
            var retired = (state.Installed?.Parts ?? []).Except(retained).ToArray();
            var installed = new Installation(item.Version, after, [.. retained, .. nextParts], desired, ordered.ToArray());
            report($"写入 VPK {nextParts.Sum(x => x.Bytes) + new FileInfo(output).Length:N0} 字节 · {timer.Elapsed.TotalSeconds:F1} 秒");
            report($"提交前缓存和暂存占用 · {Directory.EnumerateFiles(stage).Concat(Directory.EnumerateFiles(cache)).Sum(path => new FileInfo(path).Length):N0} 字节");
            Commit(item, state, new(item.Version, item.Directory, stage, basis.Index, originalIndex,
                after, nextParts, retired, installed));
            report($"安装完成 · {total.Elapsed.TotalSeconds:F1} 秒");
        }
        finally
        {
            if (cache != null)
                ReleaseStage(item, cache, cacheRoot);
            ReleaseStage(item, stage);
        }
    }

    // 一键还原复用安装的提交机制，把工坊索引切回基线，并把 Mod 分卷交给清理流程。
    public void Restore(WorkshopItem item)
    {
        Game.RequireClosed();
        var time = Stopwatch.StartNew();
        AssertVersion(item);
        if (WorkshopRepair.IsPending(Storage, item.Id))
            throw new InvalidOperationException("请先完成 Steam 校验，或恢复暂存的工坊文件。");
        var state = Refresh(item);
        var basis = RequireBaseline(item, state);
        if (state.Installed == null)
            return;
        var stage = NewStage(item, state);
        try
        {
            CopyAndFlush(basis.Snapshot, Path.Combine(stage, basis.Index), "还原工坊索引");
            Commit(item, state, new(item.Version, item.Directory, stage, basis.Index,
                state.Installed.IndexId, basis.IndexId, [], state.Installed.Parts, null));
            report($"已还原 · {time.Elapsed.TotalSeconds:F1} 秒");
        }
        finally
        {
            ReleaseStage(item, stage);
        }
    }

    private Baseline RequireBaseline(WorkshopItem item, ProjectState state)
    {
        var basis = state.Baseline;
        if (state.Pending != null || basis == null || basis.Version != item.Version ||
            !SamePath(basis.Target, item.Directory) || !File.Exists(basis.Snapshot))
            throw new InvalidOperationException("需要先为当前工坊版本确认并建立基线。");
        if (basis.Parts.Any(part => !part.Matches(item.Directory)) ||
            (state.Installed?.Parts ?? []).Any(part => !part.Matches(item.Directory)))
            throw new InvalidOperationException("原始分卷或已安装分卷发生了外部变化。");
        if (IndexId(Path.Combine(item.Directory, basis.Index)) != (state.Installed?.IndexId ?? basis.IndexId))
            throw new InvalidOperationException("游戏侧索引发生了外部变化。");
        if (IndexId(basis.Snapshot) != basis.IndexId)
            throw new InvalidOperationException("还原索引已发生变化，请重新确认基线。");
        return basis;
    }

    // 先保存待提交记录，再放入新分卷，最后替换索引。索引切换后游戏才会引用新分卷。
    private void Commit(WorkshopItem item, ProjectState state, Pending pending)
    {
        Progress?.Invoke(new("提交工坊索引"));
        Game.RequireClosed();
        state.Pending = pending;
        Save(item.Id, state);
        try
        {
            AssertVersion(item);
            var target = Path.Combine(item.Directory, pending.Index);
            var stagedIndex=Path.Combine(pending.Stage,pending.Index);
            if (IndexId(target) != pending.Before)
                throw new InvalidOperationException("提交前工坊索引发生变化。");
            foreach (var part in pending.NewParts)
            {
                Game.RequireClosed();
                File.Move(Path.Combine(pending.Stage, part.Name), Path.Combine(item.Directory, part.Name));
            }
            AssertVersion(item);
            if (IndexId(target) != pending.Before || state.Baseline?.Parts.Any(part => !part.Matches(item.Directory)) == true)
                throw new InvalidOperationException("提交时工坊文件发生变化。");
            if(IndexId(stagedIndex)!=pending.After)
                throw new InvalidDataException("提交快照的 SHA-256 不匹配；不会替换工坊索引。");
            Game.RequireClosed();
            File.Replace(stagedIndex, target, null);
            Recover(item, state);
        }
        catch
        {
            try { Recover(resolve(item.Id), state); }
            catch (Exception error) { report($"保留待恢复事务 · {error.Message}"); }
            throw;
        }
    }

    // 读取磁盘上的索引判断切换是否完成。索引属于新版时补写记录，仍为旧版时回收未用的新分卷。
    private ProjectState Recover(WorkshopItem current, ProjectState state)
    {
        Game.RequireClosed();
        var journal = state.Pending!;
        RememberManagedOutput(state, state.ObservedDirectory ?? journal.Target, state.Installed);
        RememberManagedOutput(state, journal.Target, journal.Result);
        if (journal.Version != current.Version || !SamePath(journal.Target, current.Directory))
        {
            report("Steam 版本变化，旧事务停止。");
            state.ArchivedTransactions.Add(journal);
            state.Staging.RemoveAll(folder=>SamePath(folder.Path,journal.Stage));
            state.Pending = null;
            Save(current.Id, state);
            return state;
        }
        if(Path.GetFileName(journal.Index)!=journal.Index)throw new InvalidDataException("事务索引名称异常。");
        var index = Path.Combine(current.Directory, journal.Index);
        var value = IndexId(index);
        ModRevision[] retiredModFiles = [];
        if (value == journal.After)
        {
            if (journal.Result?.Parts.Any(part => !part.Matches(current.Directory)) == true ||
                state.Baseline?.Parts.Any(part=>!part.Matches(current.Directory))==true)
                throw new InvalidDataException("索引已切换，但安装分卷缺失或已发生变化。");
            var prior = state.Installed?.Revisions ?? [];
            state.Installed = journal.Result;
            state.LastAppliedMods = journal.Result?.Mods.ToArray() ?? [];
            foreach (var revision in journal.Result?.Revisions ?? [])
            {
                state.ModRevisions.RemoveAll(existing => SamePath(existing.Key, revision.Key));
                state.ModRevisions.Add(revision);
                // 仅兼容升级前已经开始、现在才完成的旧文件更换事务。
                if (SamePath(journal.ReplacedMod, revision.Key) && modFiles.LegacyDigest(current.Id, revision.Package.File) != null)
                    state.PackageInfo[revision.Key] = revision.Package;
            }
            foreach (var revision in prior)
                if (!(journal.Result?.Mods ?? []).Contains(revision.Key, StringComparer.OrdinalIgnoreCase) &&
                    state.ModBaselines.ContainsKey(revision.Key) && !SamePath(ModCatalog.Source(state, revision.Key), revision.Snapshot))
                    state.ModRevisions.RemoveAll(existing => SamePath(existing.Key, revision.Key));
            retiredModFiles = prior;
            state.Cleanup.AddRange(journal.RetiredParts);
        }
        else if (value == journal.Before)
        {
            state.Cleanup.AddRange(journal.NewParts);
        }
        else
        {
            throw new InvalidOperationException("工坊索引既不是提交前也不是提交后的状态。请检查外部修改。");
        }
        Game.RequireClosed();
        state.Pending = null;
        Save(current.Id, state);
        foreach (var revision in retiredModFiles)
            modFiles.ReleaseIfUnused(current.Id, revision.Key, revision.Snapshot, state);
        RetryCleanup(current, state);
        DeleteStage(current.Directory, journal.Stage);
        return state;
    }

    public void DeleteMod(ulong id, string key)
    {
        var state = Read(id);
        if (state.Pending != null || (state.Installed?.Mods ?? []).Contains(key, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("请先卸载这个 Mod 并完成待恢复事务。");
        var current = ModCatalog.Info(state, key)?.File;
        var retired = FindRevision(state.ModRevisions, key)?.Snapshot;
        state.Imported.RemoveAll(path => SamePath(path, key));
        state.Selected.RemoveAll(path => SamePath(path, key));
        state.ModRevisions.RemoveAll(revision => SamePath(revision.Key, key));
        state.ModTags.Remove(key);
        state.PackageInfo.Remove(key);
        state.ModBaselines.Remove(key);
        Save(id, state);
        var removed = modFiles.ReleaseIfUnused(id, key, current, state);
        if (!SamePath(current, retired))
            modFiles.ReleaseIfUnused(id, key, retired, state);
        report(removed || !File.Exists(current) ? "Mod 已删除。外部原文件未修改。" :
            "Mod 已从项目删除。旧格式或仍被引用的文件保留在原处。");
    }

    private static ModRevision? FindRevision(IEnumerable<ModRevision>? revisions, string key) =>
        revisions?.FirstOrDefault(revision => SamePath(revision.Key, key));

    // 只删除清单中仍与记录一致、且当前索引已不再引用的分卷。被占用的文件留待下次重试。
    private void RetryCleanup(WorkshopItem item, ProjectState state)
    {
        if(Game.Running()!=false) return;
        AssertVersion(item);
        var index = new Vpk(FindIndex(item));
        var referenced = index.Entries.Values.Select(x => Vpk.PartName(index.Prefix, x.Archive)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        long released = 0;
        foreach (var part in state.Cleanup.ToArray())
        {
            var path = Path.Combine(item.Directory, part.Name);
            if (!File.Exists(path) || !part.Matches(item.Directory))
            {
                state.Cleanup.Remove(part);
                continue;
            }
            if (referenced.Contains(part.Name))
                continue;
            if (Game.Running()==false && TryDelete(path))
            {
                state.Cleanup.Remove(part);
                released += part.Bytes;
            }
        }
        Save(item.Id, state);
        if (released > 0)
            report($"已清理过期分卷 · {released:N0} 字节。");
    }

    // 内容相同的旧 Mod 分卷条目直接复用。其余改动写进暂存目录，使用尚未被占用的分卷编号。
    private static FileStamp[] WriteChanges(string stage, string folder, Vpk current, Installation? previous,
        Dictionary<string, VpkEntry> changes, Dictionary<string, VpkEntry> overlay)
    {
        var unused = Enumerable.Range(0, Vpk.Inline).Select(i => (ushort)i)
            .Where(i => !File.Exists(Path.Combine(folder, Vpk.PartName(current.Prefix, i))));
        using var numbers = unused.GetEnumerator();
        var previousParts = (previous?.Parts ?? []).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = new List<string>();
        FileStream? shard = null;
        ushort archive = 0;
        try
        {
            foreach (var entry in changes.Values)
            {
                if (current.Entries.TryGetValue(entry.Name, out var old) &&
                    old.Size == entry.Size && old.Crc == entry.Crc && old.Archive != Vpk.Inline &&
                    previousParts.Contains(Vpk.PartName(current.Prefix, old.Archive)) && SameContent(old, entry))
                {
                    overlay[entry.Name] = old;
                    continue;
                }
                if (shard == null || shard.Position > 0 && shard.Position + entry.Size > 200L * 1024 * 1024)
                {
                    if (shard != null)
                    {
                        shard.Flush(flushToDisk: true);
                        shard.Dispose();
                    }
                    if (!numbers.MoveNext())
                        throw new InvalidOperationException("没有剩余的 VPK 分卷编号。");
                    archive = numbers.Current;
                    var path = Path.Combine(stage, Vpk.PartName(current.Prefix, archive));
                    shard = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024);
                    added.Add(path);
                }
                var offset = checked((uint)shard.Position);
                entry.CopyTo(shard);
                overlay[entry.Name] = entry with { Archive = archive, Offset = offset,
                    Length = checked((uint)entry.Size), Preload = [] };
            }
            shard?.Flush(flushToDisk: true);
        }
        finally { shard?.Dispose(); }
        return added.Select(FileStamp.Read).ToArray();
    }

    private static bool SameContent(VpkEntry a, VpkEntry b)
    {
        using var x = new FileStream(a.Carrier, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var y = new FileStream(b.Carrier, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (a.Size != b.Size || a.Preload.Length != 0)
            return false;
        x.Position = a.CarrierOffset;
        y.Position = b.CarrierOffset;
        Span<byte> left = stackalloc byte[8192];
        Span<byte> right = stackalloc byte[8192];
        var preload = b.Preload.AsSpan();
        while (!preload.IsEmpty)
        {
            var count = Math.Min(left.Length, preload.Length);
            x.ReadExactly(left[..count]);
            if (!left[..count].SequenceEqual(preload[..count]))
                return false;
            preload = preload[count..];
        }
        var remaining = b.Length;
        while (remaining > 0)
        {
            var count = (int)Math.Min((uint)left.Length, remaining);
            x.ReadExactly(left[..count]);
            y.ReadExactly(right[..count]);
            if (!left[..count].SequenceEqual(right[..count]))
                return false;
            remaining -= (uint)count;
        }
        return true;
    }

    private static FileStamp[] ReadParts(Vpk archive,CancellationToken cancel=default) =>
        archive.Entries.Values.Where(e => {cancel.ThrowIfCancellationRequested(); return e.Archive != Vpk.Inline;}).GroupBy(e => e.Carrier)
            .Select(group =>
            {
                cancel.ThrowIfCancellationRequested();
                var file = FileStamp.Read(group.Key);
                if (group.Any(entry => entry.CarrierOffset + entry.Length > file.Bytes))
                    throw new InvalidDataException($"分卷不完整：{file.Name}");
                return file;
            }).ToArray();

    private void AssertVersion(WorkshopItem item)
    {
        var current = resolve(item.Id);
        if (current.Version != item.Version || !SamePath(current.Directory, item.Directory))
            throw new InvalidOperationException("Steam 已更改当前工坊版本或目录。");
    }

    private static void EnsureSpace(string path, long bytes)
    {
        if (new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace < bytes)
            throw new IOException($"暂存可用空间不足，需要预留约 {bytes / 1_000_000:N0} MB。");
    }

    private string ProjectFolder(ulong id) => Path.Combine(Storage, id.ToString());
    private string StatePath(ulong id) => Path.Combine(ProjectFolder(id), "state.json");
    private string NewStage(WorkshopItem item, ProjectState state, string? parent = null)
        => NewStage(item.Id, state, parent ?? item.Directory);

    private string NewStage(ulong id, ProjectState state, string parent)
    {
        Game.RequireClosed();
        var path = Path.Combine(parent, $".workshop-mod-{Guid.NewGuid():N}");
        state.Staging.Add(new(parent, path));
        Save(id, state);
        return Directory.CreateDirectory(path).FullName;
    }

    private void ReleaseStage(WorkshopItem item, string stage, string? parent = null)
        => ReleaseStage(item.Id, stage, parent ?? item.Directory);

    private void ReleaseStage(ulong id, string stage, string parent)
    {
        var latest = Read(id);
        if (latest.Pending?.Stage == stage || Game.Running()!=false || !DeleteStage(parent, stage))
            return;
        latest.Staging.RemoveAll(folder => SamePath(folder.Path, stage));
        Save(id, latest);
    }

    private static string IndexId(string path,bool observation=false,CancellationToken cancel=default)
    {
        // 索引摘要用于区分磁盘上是提交前的文件还是提交后的文件。
        using var file = observation ? WorkshopObservation.Open(path) : File.OpenRead(path);
        return cancel.CanBeCanceled ? HashForAudit(file,cancel,null,long.MaxValue) : Convert.ToHexString(SHA256.HashData(file));
    }

    private Action<long> StreamProgress(string phase, long total)
    {
        var timer = Stopwatch.StartNew();
        long completed = 0;
        Progress?.Invoke(new(phase, 0, total));
        return bytes =>
        {
            completed += bytes;
            if (completed < total && timer.ElapsedMilliseconds < 120)
                return;
            Progress?.Invoke(new(phase, completed, total));
            timer.Restart();
        };
    }

    private void CopyAndFlush(string source, string destination, string phase,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        using var input = File.OpenRead(source);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
        Vpk.CopyBytes(input, output, input.Length, StreamProgress(phase, input.Length),cancel);
        cancel.ThrowIfCancellationRequested();
        output.Flush(flushToDisk: true);
    }

    private static bool SamePath(string? first, string? second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private static bool TryDelete(string file)
    {
        try { File.Delete(file); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool DeleteStage(string target, string stage)
    {
        if (!SamePath(Path.GetDirectoryName(Path.GetFullPath(stage)), Path.GetFullPath(target)) ||
            !Path.GetFileName(stage).StartsWith(".workshop-mod-", StringComparison.Ordinal))
            return false;
        if (!Directory.Exists(stage))
            return true;
        try
        {
            if (File.GetAttributes(stage).HasFlag(FileAttributes.ReparsePoint))
                return false;
            Directory.Delete(stage, recursive: true);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
