namespace WorkshopModManager;

// 此处的基线仅描述经确认的 Mod 全量文件，不是工坊的基线。
public sealed record ModFileBaseline(string Fingerprint, long Size);

internal sealed record ModBaselineReview(ModPackage Candidate, string Fingerprint, string CurrentFile, string? CurrentFingerprint)
{
    public bool SameContent => string.Equals(Fingerprint, CurrentFingerprint, StringComparison.OrdinalIgnoreCase);
}

public sealed partial class Installer
{
    public string ProjectModDirectory(ulong id) => modFiles.Root(id);

    private ModFileBaseline? GetModBaseline(ulong id, ProjectState state, string key)
    {
        if (ModCatalog.Info(state, key) is not { } package)
            return null;
        if (state.ModBaselines.TryGetValue(key, out var current) && current.Size == package.Size &&
            current.Fingerprint is { Length: 64 } hash && hash.All(Uri.IsHexDigit) &&
            (modFiles.Owns(id, key, package.File) || modFiles.ProjectDigest(id, key, package.File) is { } version && SamePath(version, hash)))
            return current;
        return modFiles.LegacyDigest(id, package.File) is { } fingerprint ? new(fingerprint, package.Size) : null;
    }

    internal string? FindProjectModFile(ulong id, ProjectState state, string key) =>
        GetModBaseline(id, state, key) != null ? ModCatalog.Info(state, key)!.File : null;

    // Explorer is read-only. An explicit arrangement operation handles the old layouts.
    internal string GetExplorerProjectModFile(ulong id, string key)
    {
        var state = Read(id);
        if (!state.Imported.Contains(key, StringComparer.OrdinalIgnoreCase) ||
            ModCatalog.Info(state, key) is not { } package ||
            GetModBaseline(id, state, key) is not { } baseline)
            throw new FileNotFoundException("项目副本不存在。可使用「重建 Mod 基线」重新登记。");
        modFiles.ValidateReadablePath(id, package.File);
        if (!File.Exists(package.File)) throw new FileNotFoundException("项目副本缺失。", package.File);
        return package.File;
    }

    internal (int Copied, int Skipped) FlattenProjectMods(ulong id, CancellationToken cancel)
    {
        var state = Read(id);
        if (state.Pending != null || state.Staging.Count > 0 || WorkshopRepair.IsPending(Storage, id))
            throw new InvalidOperationException("请先完成或恢复工坊保护事务，再整理包文件。");
        var copied = new Dictionary<string, (string Destination, string Hash)>(StringComparer.OrdinalIgnoreCase);
        var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var published = false;
        Installer.PackageIoLane.Wait(cancel);
        try
        {
            var directoryCreated = false;
            string Arrange(string source, string key, ModPackage package, string? hash, long length)
            {
                cancel.ThrowIfCancellationRequested();
                if (modFiles.Owns(id, key, source) || !modFiles.IsAuditLocation(id, key, source) &&
                    modFiles.InstalledDigest(id, key, new(key, source, package, hash)) == null)
                    return source;
                if (hash is not { Length: 64 } || !hash.All(Uri.IsHexDigit))
                {
                    skipped.Add(source);
                    return source;
                }
                if (copied.TryGetValue(source, out var prior))
                {
                    if (!SamePath(prior.Hash, hash))
                        throw new InvalidDataException("同一历史包对应了不同的登记摘要，未改变旧记录。");
                    return prior.Destination;
                }
                if (!directoryCreated)
                {
                    DataLocation.CheckPlain(Storage);
                    DataLocation.CheckPlain(StorageSettings.ProjectFolder(Storage, id));
                    Directory.CreateDirectory(ProjectModDirectory(id));
                    DataLocation.CheckPlain(ProjectModDirectory(id));
                    directoryCreated = true;
                }
                EnsureSpace(ProjectModDirectory(id), length);
                var target = modFiles.MoveLegacyCopy(id, key, package, source, hash, length, cancel,
                    n => Progress?.Invoke(new("复制并核验旧 Mod 副本", n, checked(length * 2))));
                copied[source] = (target, hash);
                return target;
            }
            foreach (var (key, mod) in state.PackageInfo.ToArray())
            {
                state.ModBaselines.TryGetValue(key, out var baseline);
                state.PackageInfo[key] = mod with { File = Arrange(mod.File, key, mod, baseline?.Fingerprint, baseline?.Size ?? mod.Size) };
            }
            ModRevision Revision(ModRevision r)
            {
                var file = Arrange(r.Snapshot, r.Key, r.Package, r.Fingerprint, r.Package.Size);
                return r with { Snapshot = file, Package = r.Package with { File = SamePath(r.Package.File, r.Snapshot) ? file : r.Package.File } };
            }
            Installation? InstalledRecord(Installation? installed) => installed == null ? null :
                installed with { Revisions = installed.Revisions?.Select(Revision).ToArray() };
            state.ModRevisions = state.ModRevisions.Select(Revision).ToList();
            state.Installed = InstalledRecord(state.Installed);
            state.PreviousInstallation = InstalledRecord(state.PreviousInstallation);
            state.ArchivedTransactions = state.ArchivedTransactions.Select(t => t with { Result = InstalledRecord(t.Result) }).ToList();
            cancel.ThrowIfCancellationRequested();
            if (copied.Count > 0) Save(id, state);
            published = true;
            return (copied.Count, skipped.Count);
        }
        finally
        {
            Installer.PackageIoLane.Release();
            if (!published && !File.Exists(StatePath(id) + ".pending"))
                foreach (var entry in copied.Values)
                    modFiles.ReleaseIfUnused(id, "", entry.Destination, Read(id));
        }
    }

    internal bool HasModBaseline(ulong id, ProjectState state, string key)
    {
        if (GetModBaseline(id, state, key) is not { } baseline)
            return false;
        try
        {
            var file = new FileInfo(ModCatalog.Info(state, key)!.File);
            return file.Exists && file.Length == baseline.Size;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal ModBaselineReview InspectModBaseline(ulong id, string key, string? candidatePath = null)
    {
        var state = Read(id);
        if (!state.Imported.Contains(key, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("请选择已经导入的 Mod。");
        var path = candidatePath ?? FindProjectModFile(id, state, key)
            ?? throw new FileNotFoundException("没有项目内的 Mod 文件，请选择本机的 VPKMOD 文件。");
        path = Path.GetFullPath(path);
        if (path.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
            throw new IOException("请选择本机磁盘上的 VPKMOD 文件。");

        using var source = File.OpenRead(path);
        var candidate = ModPackage.Read(path);
        if (!candidate.WorkshopIds.Contains(id))
            throw new InvalidDataException("所选 VPKMOD 不属于当前工坊项目。");
        var current = ModCatalog.Source(state, key);
        if (SamePath(current, candidate.File) && ModCatalog.Info(state, key) is { } tracked)
            candidate = candidate with { OriginalFile = tracked.OriginalFile, OriginalModified = tracked.OriginalModified };
        return new(candidate, ModVersions.Identify(source), current, GetModBaseline(id, state, key)?.Fingerprint);
    }

    internal void RebuildModBaseline(ulong id, string key, ModBaselineReview review)
    {
        var state = Read(id);
        if (state.Pending != null || !state.Imported.Contains(key, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("登记已变更或仍有待处理事务，请重新检查。");
        var current = ModCatalog.Source(state, key);
        if (!SamePath(current, review.CurrentFile) || !SamePath(GetModBaseline(id, state, key)?.Fingerprint, review.CurrentFingerprint))
            throw new InvalidOperationException("Mod 基线自检查后发生变化，请重新检查。");
        if (state.Imported.Any(other => !SamePath(other, key) &&
            (SamePath(ModCatalog.Source(state, other), review.Candidate.File) ||
             SamePath(ModCatalog.Info(state, other)?.OriginalFile, review.Candidate.File))))
            throw new InvalidOperationException("所选文件已经属于另一个已导入的 Mod。");

        EnsureSpace(ProjectModDirectory(id), review.Candidate.Size);
        var copy = modFiles.CopyInto(id, key, review.Candidate, review.Fingerprint, StreamProgress("复制 Mod 并重建基线", review.Candidate.Size));
        try
        {
            state.PackageInfo[key] = copy.Package;
            state.ModBaselines[key] = copy.Baseline;
            if (!(state.Installed?.Mods ?? []).Contains(key, StringComparer.OrdinalIgnoreCase))
                state.ModRevisions.RemoveAll(revision => SamePath(revision.Key, key));
            Save(id, state);
        }
        catch
        {
            if (copy.Created)
                modFiles.ReleaseIfUnused(id, key, copy.Package.File, Read(id));
            throw;
        }
        modFiles.ReleaseIfUnused(id, key, current, state);
        report("Mod 基线已重建；已安装版次没有改变。");
    }
}
