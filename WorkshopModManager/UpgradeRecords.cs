using System.IO.Compression;
using System.Reflection;

namespace WorkshopModManager;

public static class UpgradeRecords
{
    private const string VersionFile = "app-version";
    private const string BackupFile = "上次升级前的项目记录.zip";

    public static Version CurrentVersion { get; } =
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);

    // 安装版和免安装版共用数据目录。测试可通过环境变量指定独立目录。
    public static string DataDirectory => DataLocation.Active;

    public static string BackupPath(string data) => Path.Combine(data, BackupFile);

    // 新版首次打开时先备份项目和设置记录，再写入新版标记。备份只收录下面列出的记录文件。
    public static void Prepare(string data, Version version)
    {
        Directory.CreateDirectory(data);
        var marker = Path.Combine(data, VersionFile);
        var current = Normalize(version);
        if (CheckReadableVersion(data, required: false, compatible: current) == current)
            return;

        var records = new List<string>();
        AddIfPresent(records, Path.Combine(data, "settings.json"));
        AddIfPresent(records, marker);
        foreach (var folder in Directory.EnumerateDirectories(data))
        {
            if (!ulong.TryParse(Path.GetFileName(folder), out _) ||
                File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
                continue;
            AddIfPresent(records, Path.Combine(folder, "state.json"));
            AddIfPresent(records, Path.Combine(folder, "state.json.pending"));
            AddIfPresent(records, Path.Combine(folder, "workshop-repair.json"));
        }
        if (records.Count > 0)
            SaveBackup(data, records);
        var temporary = marker + ".pending";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(System.Text.Encoding.UTF8.GetBytes(current.ToString(3)));
            file.Flush(flushToDisk: true);
        }
        File.Move(temporary, marker, overwrite: true);
    }

    internal static Version? CheckReadableVersion(string data, bool required, Version? compatible = null)
    {
        var marker = Path.Combine(data, VersionFile);
        DataLocation.CheckPlain(marker, missingAllowed: !required);
        if (!File.Exists(marker))
        {
            if (required || Directory.Exists(marker))
                throw new IOException("无法读取该数据目录的版本记录：" + marker);
            return null;
        }
        if (!Version.TryParse(File.ReadAllText(marker).Trim(), out var saved))
            throw new InvalidDataException($"无法读取上次使用的程序版本。\n{marker}");
        var previous = Normalize(saved);
        if (Normalize(compatible ?? CurrentVersion) < previous)
            throw new InvalidOperationException($"这些项目记录已由 {previous.ToString(3)} 打开，请使用该版本或更新的程序。");
        return previous;
    }

    private static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(0, version.Build));

    private static void AddIfPresent(List<string> records, string path)
    {
        if (File.Exists(path))
            records.Add(path);
    }

    private static void SaveBackup(string data, List<string> records)
    {
        var backup = BackupPath(data);
        var temporary = backup + ".pending";
        var expected=new Dictionary<string,string>(StringComparer.Ordinal);
        using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                foreach (var record in records)
                {
                    var key=Path.GetRelativePath(data,record).Replace('\\','/');
                    using var input=new FileStream(record,FileMode.Open,FileAccess.Read,FileShare.Read);
                    expected[key]=ModVersions.Identify(input);
                    input.Position=0;
                    using var entry=archive.CreateEntry(key,CompressionLevel.Optimal).Open();
                    input.CopyTo(entry);
                }
            output.Flush(flushToDisk: true);
        }
        using(var archived=ZipFile.OpenRead(temporary)) VerifyRecords(archived,expected);
        File.Move(temporary, backup, overwrite: true);
    }
    internal static void VerifyRecords(ZipArchive archive,IReadOnlyDictionary<string,string> expected)
    {
        if(archive.Entries.Count!=expected.Count)throw new InvalidDataException("升级记录备份条目数量错误；程序版本未推进。");
        foreach(var (name,hash) in expected)
        {
            var entry=archive.GetEntry(name)??throw new InvalidDataException("升级记录备份缺文件："+name);
            using var input=entry.Open();
            if(ModVersions.Identify(input)!=hash)throw new InvalidDataException("升级记录备份 SHA-256 校验失败："+name);
        }
    }
}
