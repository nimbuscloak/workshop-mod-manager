using Microsoft.Win32;
using ValveKeyValue;

namespace WorkshopModManager;

// Version 是 Steam 记录的已安装内容编号。相同项目可能出现在不同的 Steam 库中。
public record WorkshopItem(ulong Id, string SteamApps, string Directory, string Version)
{
    public string ReadTitle()
    {
        var path = Path.Combine(Directory, "publish_data.txt");
        if (File.Exists(path))
        {
            try
            {
                using var input = WorkshopObservation.Open(path);
                var root = KVSerializer.Create(KVSerializationFormat.KeyValues1Text).Deserialize(input).Root;
                if (root.TryGetValue("title", out var title) && !string.IsNullOrWhiteSpace(title.ToString()))
                    return title.ToString();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException) { }
        }
        return Id == SteamLibrary.Zed ? "ZED Addons" : $"工坊项目 {Id}";
    }
}

public sealed class SteamLibrary(string? steamRoot = null)
{
    public const ulong Zed = 3191706064;
    private static KVObject Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return KVSerializer.Create(KVSerializationFormat.KeyValues1Text).Deserialize(file).Root;
    }

    // 遍历本机 Steam 库，从 CS2 工坊清单的 WorkshopItemsInstalled 读取实际安装的版本。
    private HashSet<string> Libraries()
    {
        var steam = steamRoot ?? Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
        if (string.IsNullOrWhiteSpace(steam))
            throw new InvalidOperationException("找不到 Steam 安装位置。");
        var rootApps = Path.Combine(steam, "steamapps");
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(rootApps) };
        var list = Path.Combine(rootApps, "libraryfolders.vdf");
        if (File.Exists(list))
        {
            foreach (var entry in Read(list).Children)
            {
                if (!uint.TryParse(entry.Key, out _))
                    continue;
                var path = entry.Value.IsCollection && entry.Value.TryGetValue("path", out var value)
                    ? value.ToString() : entry.Value.IsCollection ? "" : entry.Value.ToString();
                if (!string.IsNullOrEmpty(path))
                    libraries.Add(Path.GetFullPath(Path.Combine(path, "steamapps")));
            }
        }
        return libraries;
    }

    private static IReadOnlyList<WorkshopItem> Registrations(IEnumerable<string> libraries, ulong? strictId = null)
    {
        var items = new List<WorkshopItem>();
        foreach (var library in libraries)
        {
            var manifest = Path.Combine(library, "workshop", "appworkshop_730.acf");
            if (!File.Exists(manifest))
                continue;
            if (!Read(manifest).TryGetValue("WorkshopItemsInstalled", out var contents))
                continue;
            foreach (var entry in contents.Children)
            {
                if (!ulong.TryParse(entry.Key, out var id))
                    continue;
                if (!entry.Value.TryGetValue("manifest", out var installedManifest))
                {
                    if (id == strictId) throw new InvalidDataException("当前登记缺少版本，不能确认该暂存事务的身份。");
                    continue;
                }
                var version = installedManifest.ToString();
                var folder = Path.Combine(library, "workshop", "content", "730", id.ToString());
                if (ulong.TryParse(version, out var manifestId) && manifestId > 0)
                    items.Add(new(id, library, folder, version));
                else if (id == strictId)
                    throw new InvalidDataException("当前登记版本无效；保留暂存，不写入。");
            }
        }
        return items;
    }

    public IReadOnlyList<WorkshopItem> ReadInstalled() =>
        Registrations(Libraries()).Where(item => Directory.Exists(item.Directory)).ToArray();

    // A missing manifest is not permission to restore. The fallback is for reading
    // the staged originals or explicitly requesting that exact ID from Steam only.
    internal (WorkshopItem Recorded, bool Installed) ResolveRepair(ulong id, WorkshopRepairRecord record)
    {
        if (id == 0 || record.Completed || !Path.IsPathFullyQualified(record.Target) ||
            !ulong.TryParse(record.Version, out var version) || version == 0)
            throw new InvalidDataException("原暂存记录缺少可核验的项目身份。");
        var libs = Libraries();
        var roots = libs.Select(l => new WorkshopItem(id, l,
            Path.GetFullPath(Path.Combine(l, "workshop", "content", "730", id.ToString(System.Globalization.CultureInfo.InvariantCulture))), record.Version))
            .Where(x => string.Equals(x.Directory, record.Target, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (roots.Length != 1)
            throw new InvalidDataException("暂存目标不是当前已登记 Steam 库中该项目的唯一原路径；未写入。");
        var origin = roots[0];
        var parent = Directory.GetParent(origin.Directory)!;
        if (!parent.Exists) throw new DirectoryNotFoundException("原工坊父目录不存在；不会重建或选择另一目录。");
        for (DirectoryInfo? p = Directory.Exists(origin.Directory) ? new DirectoryInfo(origin.Directory) : parent;
             p != null; p = p.Parent)
            if (p.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("原工坊路径经过重定向；保留暂存，不写入。");
        var known = Registrations(libs, id).Where(x => x.Id == id).ToArray();
        if (known.Length > 1 || known.Length == 1 && (!string.Equals(known[0].Directory,origin.Directory,StringComparison.OrdinalIgnoreCase)
            || known[0].Version != record.Version))
            throw new InvalidOperationException("当前登记的安装位置或版本与原暂存不符；未发起下载或回写。请保留原件用于单独恢复。");
        return (origin, known.Length == 1 && Directory.Exists(origin.Directory));
    }

    // 写入工坊文件前必须有唯一的本地安装位置，避免误选另一处 Steam 库。
    public WorkshopItem Resolve(ulong id)
    {
        var matches = ReadInstalled().Where(item => item.Id == id).ToList();
        if (matches.Count != 1)
            throw new InvalidOperationException(matches.Count == 0
                ? $"Steam 尚未安装工坊项目 {id}。"
                : $"在多个 Steam 库里发现项目 {id}。请先通过 Steam 确定当前库。");
        return matches[0];
    }
}
