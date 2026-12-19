using System.IO.Hashing;
using System.Security.Cryptography;
using System.Text;
using K4os.Compression.LZ4.Streams;

namespace WorkshopModManager;

// 目录条目记录资源的位置。Preload 是存放在目录中的前导字节，Carrier 指向剩余字节所在的文件。
public record VpkEntry(string Name, uint Crc, ushort Archive, uint Offset, uint Length, byte[] Preload,
    string Carrier, long CarrierOffset)
{
    public long Size => Length + (long)Preload.Length;

    public void CopyTo(Stream target)
    {
        target.Write(Preload);
        if (Length > 0)
            Vpk.CopyRange(Carrier, CarrierOffset, Length, target);
    }

    public byte[] Read(int maximum)
    {
        if (Size > maximum)
            throw new InvalidDataException($"资源太大：{Name}");
        using var result = new MemoryStream((int)Size);
        CopyTo(result);
        var bytes = result.ToArray();
        if (Crc32.HashToUInt32(bytes) != Crc)
            throw new InvalidDataException($"资源 CRC 不符：{Name}");
        return bytes;
    }
}

public sealed class Vpk
{
    public const uint Magic = 0x55AA1234;
    // 这个分卷编号表示资源数据内嵌在索引文件中。
    public const ushort Inline = 0x7fff;
    private const int MaxTree = 64 * 1024 * 1024;
    public string IndexPath { get; }
    public string Prefix { get; }
    public long DataOffset { get; }
    public uint DataSize { get; }
    public Dictionary<string, VpkEntry> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);

    // 这里只读取目录及其中的前导字节。读取备份索引时可指定工坊目录，使条目仍指向原始分卷。
    public Vpk(string indexPath, string? archiveDirectory = null, string? prefix = null,bool observation=false,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        IndexPath = indexPath;
        var stem = Path.GetFileNameWithoutExtension(indexPath);
        Prefix = prefix ?? (stem.EndsWith("_dir", StringComparison.OrdinalIgnoreCase) ? stem[..^4] : stem);
        using var index = observation ? WorkshopObservation.Open(indexPath) : File.OpenRead(indexPath);
        using var input = new BinaryReader(index);
        if (input.ReadUInt32() != Magic)
            throw new InvalidDataException("无效的 VPK 文件。");
        var version = input.ReadUInt32();
        var treeSize = input.ReadUInt32();
        if (version != 1 && version != 2 || treeSize > MaxTree)
            throw new InvalidDataException("不支持的 VPK 目录格式。");
        if (version == 2)
        {
            DataSize = input.ReadUInt32();
            input.ReadUInt32();
            input.ReadUInt32();
            input.ReadUInt32();
        }
        else
        {
            DataSize = checked((uint)(index.Length - index.Position - treeSize));
        }
        var treeBytes=new byte[(int)treeSize];
        for(var at=0;at<treeBytes.Length;)
        {
            cancel.ThrowIfCancellationRequested();
            var count=Math.Min(128*1024,treeBytes.Length-at);
            index.ReadExactly(treeBytes.AsSpan(at,count));
            at+=count;
        }
        DataOffset = index.Position;
        if (treeBytes.Length != treeSize || DataOffset + DataSize > index.Length)
            throw new InvalidDataException("VPK 目录或内嵌数据不完整。");
        using var tree = new BinaryReader(new MemoryStream(treeBytes, writable: false));
        for (var extension = ReadString(tree); extension != ""; extension = ReadString(tree))
        for (var path = ReadString(tree); path != ""; path = ReadString(tree))
        for (var name = ReadString(tree); name != ""; name = ReadString(tree))
        {
            cancel.ThrowIfCancellationRequested();
            var crc = tree.ReadUInt32();
            var preloadSize = tree.ReadUInt16();
            var archive = tree.ReadUInt16();
            var offset = tree.ReadUInt32();
            var size = tree.ReadUInt32();
            if (tree.ReadUInt16() != ushort.MaxValue || archive > Inline)
                throw new InvalidDataException("VPK 目录条目损坏。");
            var preload = tree.ReadBytes(preloadSize);
            if (preload.Length != preloadSize || archive == Inline && (long)offset + size > DataSize)
                throw new InvalidDataException("VPK 资源偏移无效。");
            var fullName = (path == " " ? "" : path + "/") + name + (extension == " " ? "" : "." + extension);
            var carrier = archive == Inline ? IndexPath : Path.Combine(archiveDirectory ??
                Path.GetDirectoryName(indexPath)!, PartName(Prefix, archive));
            if (!Entries.TryAdd(fullName, new(fullName, crc, archive, offset, size, preload, carrier,
                    archive == Inline ? DataOffset + offset : offset)))
                throw new InvalidDataException($"VPK 中有重名资源：{fullName}");
        }
        if (tree.BaseStream.Position != tree.BaseStream.Length)
            throw new InvalidDataException("VPK 目录中存在未解析的数据。");
    }

    public static string PartName(string prefix, ushort archive) => $"{prefix}_{archive:D3}.vpk";

    public static void CopyRange(string path, long offset, long length, Stream target)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024);
        if (offset < 0 || length < 0 || length > file.Length - offset)
            throw new InvalidDataException($"文件不完整：{Path.GetFileName(path)}");
        file.Position = offset;
        CopyBytes(file, target, length);
    }

    // 大资源也通过固定大小的缓冲区复制，避免把整个包装进内存。
    public static void CopyBytes(Stream source, Stream destination, long length, Action<long>? progress = null,CancellationToken cancel=default)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (length > 0)
            {
                cancel.ThrowIfCancellationRequested();
                var count = (int)Math.Min(buffer.Length, length);
                source.ReadExactly(buffer.AsSpan(0, count));
                cancel.ThrowIfCancellationRequested();
                destination.Write(buffer, 0, count);
                progress?.Invoke(count);
                length -= count;
            }
            cancel.ThrowIfCancellationRequested();
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    // 单文件输出把资源重新写入文件内部。分卷输出保留目录引用，并沿用基线中原有的内嵌数据。
    public static void WriteIndex(string path, IEnumerable<VpkEntry> entries, Vpk? inlineSource, bool flatten = false)
    {
        var payload = flatten ? entries.ToArray() : [];
        var dataSize = inlineSource?.DataSize ?? 0u;
        if (flatten)
        {
            dataSize = 0;
            var inlineEntries = new List<VpkEntry>(payload.Length);
            foreach (var entry in payload)
            {
                var length = checked((uint)entry.Size);
                inlineEntries.Add(entry with { Archive = Inline, Offset = dataSize, Length = length, Preload = [] });
                dataSize = checked(dataSize + length);
            }
            entries = inlineEntries;
        }
        using var directory = new MemoryStream();
        using var tree = new BinaryWriter(directory, Encoding.UTF8, leaveOpen: true);
        var records = entries.Select(entry =>
        {
            var at = entry.Name.LastIndexOf('/');
            var extension = entry.Name.LastIndexOf('.');
            var hasExtension = extension > at + 1 && extension < entry.Name.Length - 1;
            var folder = at == -1 ? " " : entry.Name[..at];
            return (Folder: folder, Extension: hasExtension ? entry.Name[(extension + 1)..] : " ",
                Name: hasExtension ? entry.Name[(at + 1)..extension] : entry.Name[(at + 1)..], Entry: entry);
        });
        foreach (var type in records.GroupBy(x => x.Extension).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            WriteString(tree, type.Key);
            foreach (var folder in type.GroupBy(x => x.Folder).OrderBy(group => group.Key, StringComparer.Ordinal))
            {
                WriteString(tree, folder.Key);
                foreach (var r in folder.OrderBy(x => x.Name, StringComparer.Ordinal))
                {
                    WriteString(tree, r.Name);
                    var entry = r.Entry;
                    tree.Write(entry.Crc);
                    tree.Write((ushort)entry.Preload.Length);
                    tree.Write(entry.Archive);
                    tree.Write(entry.Offset);
                    tree.Write(entry.Length);
                    tree.Write(ushort.MaxValue);
                    tree.Write(entry.Preload);
                }
                tree.Write((byte)0);
            }
            tree.Write((byte)0);
        }
        tree.Write((byte)0);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using var output = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true);
        output.Write(Magic);
        output.Write(2u);
        output.Write(checked((uint)directory.Length));
        output.Write(dataSize);
        output.Write(0u);
        output.Write(48u);
        output.Write(0u);
        directory.WriteTo(file);
        if (flatten)
        {
            foreach (var entry in payload)
                entry.CopyTo(file);
        }
        else if (inlineSource is { DataSize: > 0 })
            CopyRange(inlineSource.IndexPath, inlineSource.DataOffset, inlineSource.DataSize, file);
        output.Write(MD5.HashData(directory.GetBuffer().AsSpan(0, (int)directory.Length)));
        output.Write(MD5.HashData([]));
        file.Position = 0;
        output.Write(MD5.HashData(file));
        file.Flush(flushToDisk: true);
    }

    private static string ReadString(BinaryReader reader)
    {
        var bytes = new List<byte>();
        byte next;
        while ((next = reader.ReadByte()) != 0)
        {
            if (bytes.Count == 8192)
                throw new InvalidDataException("VPK 路径过长。");
            bytes.Add(next);
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static void WriteString(BinaryWriter writer, string value)
    {
        writer.Write(Encoding.UTF8.GetBytes(value));
        writer.Write((byte)0);
    }
}

// VPKMOD 是这里读取的外层 Mod 包，内含信息字段、可选封面和一个 VPK。
public record ModPackage(string File, string Name, string Author, ulong AuthorSteamId, ushort Type,
    ulong[] WorkshopIds, long InnerLength, long Size, DateTime Modified, bool? HasCover = null,
    string? OriginalFile = null, DateTime? OriginalModified = null)
{
    // 导入只读到内层 VPK 的长度。安装或查看包内容时传入 unpackTo，才把内层 VPK 解压到指定位置。
    public static ModPackage Read(string path, string? unpackTo = null, Action<long>? progress = null) =>
        Read(path, unpackTo, null, progress);

    internal static byte[]? ReadCover(string path)
    {
        byte[]? cover = null;
        Read(path, null, bytes => cover = bytes, null);
        return cover;
    }

    private static ModPackage Read(string path, string? unpackTo, Action<byte[]>? readCover, Action<long>? progress)
    {
        using var file = System.IO.File.OpenRead(path);
        using var header = new BinaryReader(file, Encoding.UTF8, leaveOpen: true);
        if (header.ReadUInt32() != 21253965u || header.ReadUInt64() != 730)
            throw new InvalidDataException("此文件不是受支持的 CS2 VPKMOD。");
        var count = header.ReadInt32();
        if (count is < 1 or > 1024)
            throw new InvalidDataException("VPKMOD 的目标数量无效。");
        var ids = new ulong[count];
        for (var i = 0; i < count; i++)
            ids[i] = header.ReadUInt64();
        var type = header.ReadUInt16();
        using var decoder = LZ4Stream.Decode(file, leaveOpen: true);
        using var payload = new BinaryReader(decoder, Encoding.UTF8, leaveOpen: true);
        var name = ReadLabel(payload);
        var author = ReadLabel(payload);
        var authorSteamId = payload.ReadUInt64();
        var imageLength = payload.ReadInt32();
        if (imageLength is < 0 or > 16 * 1024 * 1024)
            throw new InvalidDataException("VPKMOD 封面大小无效。");
        // 封面预览只读取包头所在的压缩段。普通导入跳过图片，安装时才解码完整 VPK。
        if (readCover == null || imageLength == 0)
            Vpk.CopyBytes(decoder, Stream.Null, imageLength);
        else
        {
            var image = new byte[imageLength];
            decoder.ReadExactly(image);
            readCover(image);
        }
        var length = payload.ReadInt64();
        if (length is < 12 or > 8L * 1024 * 1024 * 1024)
            throw new InvalidDataException("VPKMOD 的内层 VPK 大小无效。");
        if (unpackTo != null)
        {
            using var output = new FileStream(unpackTo, FileMode.CreateNew, FileAccess.Write);
            Vpk.CopyBytes(decoder, output, length, progress);
            if (decoder.ReadByte() >= 0)
                throw new InvalidDataException("VPKMOD 的 VPK 长度不匹配。");
        }
        return new(Path.GetFullPath(path), name, author, authorSteamId, type, ids, length, file.Length,
            System.IO.File.GetLastWriteTimeUtc(path), imageLength > 0);
    }

    private static string ReadLabel(BinaryReader reader)
    {
        var length = reader.Read7BitEncodedInt();
        if (length is < 0 or > 65536)
            throw new InvalidDataException("VPKMOD 的文本字段太长。");
        var data = reader.ReadBytes(length);
        if (data.Length != length)
            throw new EndOfStreamException();
        return Encoding.UTF8.GetString(data);
    }
}
