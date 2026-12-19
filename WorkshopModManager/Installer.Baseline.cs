namespace WorkshopModManager;

internal sealed record BaselineCandidate(string IndexPath, string IndexId, FileStamp[] Parts, bool ContainsManagedOutput);

public sealed record ManagedWorkshopOutput(string Target, string IndexId, FileStamp[] Parts);

public sealed partial class ProjectState
{
    public List<Baseline> ArchivedBaselines { get; set; } = [];
    public List<ManagedWorkshopOutput> KnownManagedOutputs { get; set; } = [];
}

public sealed partial class Installer
{
    private readonly Dictionary<ulong, (string Path, FileStamp Stamp, string Digest)> lastIndexDigests = [];

    // Periodic checking is read-only; never use the metadata cache to authorize a baseline change.
    internal bool IsBaselineDrifted(WorkshopItem item, ProjectState state)
    {
        if (state.Baseline is not { } basis || basis.Version != item.Version ||
            !SamePath(basis.Target, item.Directory))
            return false;
        var path = Path.Combine(item.Directory, basis.Index);
        if (!File.Exists(path) || !File.Exists(basis.Snapshot))
            return true;
        var stamp = FileStamp.Read(path);
        if (!lastIndexDigests.TryGetValue(item.Id, out var cached) || !SamePath(cached.Path, path) || cached.Stamp != stamp)
        {
            cached = (path, stamp, IndexId(path,observation:true));
            if (FileStamp.Read(path) == stamp)
                lastIndexDigests[item.Id] = cached;
            else
                return true;
        }

        var expected = state.Installed?.IndexId ?? basis.IndexId;
        return cached.Digest != expected ||
            basis.Parts.Any(part => !part.Matches(item.Directory)) ||
            (state.Installed?.Parts ?? []).Any(part => !part.Matches(item.Directory));
    }

    internal string ObserveWorkshopStructure(WorkshopItem item,CancellationToken cancel=default)
    {
        var path=FindIndex(item);
        CheckLocalPath(path);
        var before=FileStamp.Read(path);
        var archive=new Vpk(path,observation:true,cancel:cancel);
        var parts=ReadParts(archive,cancel);
        if(before!=FileStamp.Read(path) || parts.Any(p=>!p.Matches(item.Directory)))
            throw new IOException("检查期间文件已变化，不能确认结构完整。");
        return $"项目 {item.Id}：索引可读，所引用的 {parts.Length} 个分卷通过结构检查；不是对官方原包的逐字节认证。";
    }

    internal BaselineCandidate InspectBaseline(WorkshopItem item,CancellationToken cancel=default)
    {
        AssertVersion(item);
        cancel.ThrowIfCancellationRequested();
        return ReadBaselineCandidate(item, Read(item.Id),cancel);
    }

    private static BaselineCandidate ReadBaselineCandidate(WorkshopItem item, ProjectState state,CancellationToken cancel=default)
    {
        var file = FindIndex(item);
        if (File.GetAttributes(item.Directory).HasFlag(FileAttributes.ReparsePoint) ||
            File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("工坊目录或索引指向其他位置，不能建立基线。");

        var initial = FileStamp.Read(file);
        var archive = new Vpk(file,cancel:cancel);
        var parts = ReadParts(archive,cancel);
        if (!file.EndsWith("_dir.vpk", StringComparison.OrdinalIgnoreCase) && parts.Length != 0)
            throw new InvalidDataException("此 VPK 使用分卷，但缺少标准的 _dir.vpk 文件名。");
        if (parts.Any(part => File.GetAttributes(Path.Combine(item.Directory, part.Name)).HasFlag(FileAttributes.ReparsePoint)))
            throw new InvalidDataException("工坊分卷指向其他文件，不能建立基线。");

        var identifier = IndexId(file,cancel:cancel);
        if (FileStamp.Read(file) != initial || parts.Any(part => !part.Matches(item.Directory)))
            throw new IOException("检查期间工坊文件已变化。请等待 Steam 完成后重试。");
        var managed = state.KnownManagedOutputs.AsEnumerable();
        foreach (var installation in new[] { state.Installed, state.PreviousInstallation, state.Pending?.Result })
            if (installation != null)
                managed = managed.Append(new(item.Directory, installation.IndexId, installation.Parts));
        var managedNames = managed.Where(output => SamePath(output.Target, item.Directory))
            .SelectMany(output => output.Parts).Select(part => part.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var containsManaged = managed.Any(output => output.IndexId == identifier) ||
            parts.Any(part => managedNames.Contains(part.Name));
        return new(file, identifier, parts, containsManaged);
    }

    internal void EstablishExternallyVerified(WorkshopItem item, BaselineCandidate reviewed,CancellationToken cancel=default) =>
        Establish(item, replaceExisting: true, steamRepairCompleted: false, externallyVerified: reviewed,cancel:cancel);

    private static void RememberManagedOutput(ProjectState state, string target, Installation? installation)
    {
        if (installation == null || state.KnownManagedOutputs.Any(output =>
            SamePath(output.Target, target) && output.IndexId == installation.IndexId && SameParts(output.Parts, installation.Parts)))
            return;
        state.KnownManagedOutputs.Add(new(target, installation.IndexId, installation.Parts));
    }

    private static bool SameParts(FileStamp[] first, FileStamp[] second) =>
        first.Length == second.Length && first.ToHashSet().SetEquals(second);

    private static bool SameCandidate(BaselineCandidate first, BaselineCandidate second) =>
        SamePath(first.IndexPath, second.IndexPath) && first.IndexId == second.IndexId && SameParts(first.Parts, second.Parts);

    private static bool HasIntactSnapshot(Baseline baseline,CancellationToken cancel=default)
    {
        try { return File.Exists(baseline.Snapshot) && IndexId(baseline.Snapshot,cancel:cancel) == baseline.IndexId; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool SameBaseline(Baseline first, Baseline second) =>
        first.Version == second.Version && SamePath(first.Target, second.Target) &&
        SamePath(first.Index, second.Index) && first.IndexId == second.IndexId && SameParts(first.Parts, second.Parts);
}
