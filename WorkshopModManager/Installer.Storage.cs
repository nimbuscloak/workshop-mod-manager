namespace WorkshopModManager;

public sealed partial class Installer
{
    internal void ChangeAuxiliaryFolders(StorageSettings requested, bool migrate, CancellationToken cancel)
    {
        var basis = DataLocation.Normalize(requested.Baselines);
        var cache = DataLocation.Normalize(requested.Cache);
        foreach (var folder in new[] { basis, cache })
        {
            DataLocation.CheckDestination(folder, AppContext.BaseDirectory);
            if (DataLocation.Inside(folder, Storage) ||
                DataLocation.Inside(Storage, folder) &&
                !DataLocation.Same(folder, Path.Combine(Storage, "baselines")) &&
                !DataLocation.Same(folder, Path.Combine(Storage, "cache")) &&
                !DataLocation.Same(folder, Locations.Baselines) && !DataLocation.Same(folder, Locations.Cache))
                throw new IOException("高级存储位置不能覆盖项目记录或其管理文件。");
        }
        if (DataLocation.Overlap(basis, cache))
            throw new IOException("请为基线和解码缓存选择不同且互不包含的位置。");
        DataTransfer.GuardRecords(Storage, switchOnly: false);
        var aliases = new Dictionary<string, string>(Locations.SnapshotAliases ?? [], StringComparer.OrdinalIgnoreCase);
        if (migrate && !DataLocation.Same(basis, Locations.Baselines))
        {
            var moves = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Installer.PackageIoLane.Wait(cancel);
            try
            {
                foreach (var project in Directory.EnumerateDirectories(Storage))
                {
                    if (!ulong.TryParse(Path.GetFileName(project), out var id)) continue;
                    var old = Read(id);
                    foreach (var snapshot in old.ArchivedBaselines.Concat(old.Baseline == null ? [] : [old.Baseline]))
                    {
                        cancel.ThrowIfCancellationRequested();
                        var source = DataLocation.Normalize(snapshot.Snapshot);
                        var target = StorageSettings.ProjectFolder(basis, id);
                        if (DataLocation.Same(Path.GetDirectoryName(source), target) || moves.ContainsKey(source)) continue;
                        ValidateOwnedBaseline(source, id, snapshot);
                        Directory.CreateDirectory(target);
                        DataLocation.CheckPlain(target);
                        var length = new FileInfo(source).Length;
                        EnsureSpace(target, length);
                        var copy = Path.Combine(target, "baseline-" + Guid.NewGuid().ToString("N") + ".vpk");
                        var stage = copy + ".importing";
                        try
                        {
                            DataTransfer.CopyVerified(source, stage, cancel, AuditBytesPerSecond, snapshot.IndexId,
                                n => Progress?.Invoke(new("复制并核验基线快照", n, checked(length * 2))));
                            cancel.ThrowIfCancellationRequested();
                            File.Move(stage, copy);
                            moves.Add(source, copy);
                        }
                        finally { TryDelete(stage); }
                    }
                }
            }
            finally { Installer.PackageIoLane.Release(); }
            foreach (var key in aliases.Keys.ToArray())
                if (moves.TryGetValue(aliases[key], out var relocated)) aliases[key] = relocated;
            foreach (var pair in moves) aliases[pair.Key] = pair.Value;
        }
        cancel.ThrowIfCancellationRequested();
        SetLocations(new(basis, cache) { SnapshotAliases = aliases.Count > 0 ? aliases : null });
    }

    private static void ValidateOwnedBaseline(string source, ulong id, Baseline snapshot)
    {
        var name = Path.GetFileNameWithoutExtension(source);
        if (!DataLocation.Same(Path.GetFileName(Path.GetDirectoryName(source)), id.ToString()) ||
            !name.StartsWith("baseline-", StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(name[9..], "N", out _) || !DataLocation.Same(Path.GetExtension(source), ".vpk") ||
            snapshot.IndexId.Length != 64 || !snapshot.IndexId.All(Uri.IsHexDigit) ||
            DataLocation.Overlap(Path.GetDirectoryName(source)!, DataLocation.Normalize(snapshot.Target)))
            throw new IOException("无法确认此快照属于管理器：" + source);
    }
}

