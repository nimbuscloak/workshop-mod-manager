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
                using var input = File.OpenRead(path);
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
    public IReadOnlyList<WorkshopItem> ReadInstalled()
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
                    continue;
                var version = installedManifest.ToString();
                var folder = Path.Combine(library, "workshop", "content", "730", id.ToString());
                if (ulong.TryParse(version, out var manifestId) && manifestId > 0 && Directory.Exists(folder))
                    items.Add(new(id, library, folder, version));
            }
        }
        return items;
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
