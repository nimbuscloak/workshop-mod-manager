using System.Text.Json;

namespace WorkshopModManager;

// 基线需要保留以便还原，缓存用于临时解码。两者可以分别选目录。
public sealed record StorageSettings(string Baselines, string Cache)
{
    public Dictionary<string, string>? SnapshotAliases { get; init; }

    internal Baseline Resolve(Baseline baseline)
    {
        if (SnapshotAliases?.TryGetValue(baseline.Snapshot, out var path) == true)
            return baseline with { Snapshot = path };
        return baseline;
    }

    internal void Resolve(ProjectState state)
    {
        if (SnapshotAliases is not { Count: > 0 }) return;
        if (state.Baseline != null) state.Baseline = Resolve(state.Baseline);
        state.ArchivedBaselines = state.ArchivedBaselines.Select(Resolve).ToList();
    }
    public static StorageSettings Load(string data)
    {
        var path = Path.Combine(data, "settings.json");
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return new(Path.Combine(data, "baselines"), Path.Combine(data, "cache")); }
        catch (DirectoryNotFoundException) { return new(Path.Combine(data, "baselines"), Path.Combine(data, "cache")); }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("设置必须是当前数据目录中的普通文件：" + path);
        var settings = JsonSerializer.Deserialize<StorageSettings>(File.ReadAllText(path)) ??
            throw new InvalidDataException("设置文件为空。");
        return settings.SnapshotAliases == null ? settings :
            settings with { SnapshotAliases = new(settings.SnapshotAliases, StringComparer.OrdinalIgnoreCase) };
    }

    internal static void CheckReadable(string data)
    {
        var path = Path.Combine(data, "settings.json");
        // Use the same reader as Installer uses during application startup.
        var settings = Load(data);
        if (string.IsNullOrWhiteSpace(settings.Baselines) || string.IsNullOrWhiteSpace(settings.Cache) ||
            !Path.IsPathFullyQualified(settings.Baselines) || !Path.IsPathFullyQualified(settings.Cache))
            throw new InvalidDataException("基线或缓存目录设置不完整：" + path);
    }

    public static string NormalizeFolder(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    public static string ProjectFolder(string root, ulong id) => Path.Combine(root, id.ToString());

    // 写入设置前验证目录，确保以后替换程序文件时，用户的基线和缓存位于程序目录之外。
    public void Save(string data)
    {
        if (DataLocation.Overlap(Baselines, Cache))
            throw new InvalidOperationException("请为基线和缓存选择不同的目录。");
        if (IsInsideProgram(Baselines) || IsInsideProgram(Cache))
            throw new InvalidOperationException("请选择程序目录之外的基线和缓存位置。");
        DataLocation.CheckPlain(Baselines, missingAllowed: true);
        DataLocation.CheckPlain(Cache, missingAllowed: true);
        Directory.CreateDirectory(Baselines);
        Directory.CreateDirectory(Cache);
        Directory.CreateDirectory(data);
        var path = Path.Combine(data, "settings.json");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".pending";
        using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, this, new JsonSerializerOptions { WriteIndented = true });
            file.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }

    private static bool IsInsideProgram(string path)
    {
        return DataLocation.Overlap(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), path);
    }
}
