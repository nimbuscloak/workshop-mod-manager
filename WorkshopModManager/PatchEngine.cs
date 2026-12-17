using System.IO.Hashing;
using System.Text.RegularExpressions;
using ValveKeyValue;
using ValveResourceFormat;
using ValveResourceFormat.ResourceTypes;

namespace WorkshopModManager;

// 将 .patch 中的 KV3 操作应用到资源。生成的新资源放在暂存目录，供安装流程写入 VPK。
internal static class PatchEngine
{
    public static string DescribeTarget(VpkEntry patch)
    {
        try
        {
            using var definition = new MemoryStream(patch.Read(16 * 1024 * 1024), writable: false);
            var root = KVSerializer.Create(KVSerializationFormat.KeyValues3Text).Deserialize(definition).Root;
            return root.TryGetValue("patch_setting", out var setting)
                ? Text(setting, "target_path")
                : patch.Name[..^6];
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return $"无法读取补丁 · {error.Message}";
        }
    }

    // simple 按完整资源路径定位。global 用正则匹配资源路径。两者都在合成中的索引里找目标。
    public static void Apply(VpkEntry patch, string stage, Dictionary<string, VpkEntry> overlay,
        Dictionary<string, VpkEntry> changes)
    {
        using var definition = new MemoryStream(patch.Read(16 * 1024 * 1024), writable: false);
        var root = KVSerializer.Create(KVSerializationFormat.KeyValues3Text).Deserialize(definition).Root;
        var modern = root.TryGetValue("patch_setting", out var setting);
        var target = modern ? Text(setting, "target_path").Replace('\\', '/') : patch.Name[..^6];
        var mode = modern ? Text(setting, "mode") : "simple";
        if (mode.Equals("global", StringComparison.OrdinalIgnoreCase))
            target = Text(setting, "target_path");
        var targets = mode.ToLowerInvariant() switch
        {
            "" or "simple" or "0" => overlay.TryGetValue(target, out var entry) ? [entry] : Array.Empty<VpkEntry>(),
            "global" or "1" => overlay.Values.Where(e => RegexMatch(target, e.Name)).ToArray(),
            _ => throw new NotSupportedException($"不支持的补丁匹配模式 {mode}：{patch.Name}")
        };
        if (target == "" || targets.Length == 0)
            throw new InvalidDataException($"补丁未找到资源：{patch.Name} → {target}");
        if (Values(root, "graph_patches").Any())
            throw new NotSupportedException($"暂不支持结构化 graph_patches：{patch.Name}");
        var blocks = modern
            ? Values(root, "block_patches").Select(x => (Index: ReadIndex(x, "index"), Spec: x)).ToArray()
            : root.Children.Select(x => (Index: int.Parse(x.Key), Spec: x.Value)).ToArray();
        var references = Values(root, "resource_patches").ToArray();
        if (blocks.Length == 0 && references.Length == 0)
            throw new InvalidDataException($"补丁内没有操作：{patch.Name}");
        var changesMade = false;
        foreach (var item in targets)
        {
            try
            {
                var replacement = PatchResource(item, stage, references, blocks);
                if (ReferenceEquals(replacement, item))
                    continue;
                changesMade = true;
                overlay[item.Name] = replacement;
                changes[item.Name] = replacement;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                throw new InvalidDataException($"{patch.Name} → {item.Name}：{error.Message}", error);
            }
        }
        if (!changesMade)
            throw new InvalidDataException($"补丁匹配到了资源，但没有找到可修改的字段或引用：{patch.Name}");
    }

    private static VpkEntry PatchResource(VpkEntry entry, string stage, KVObject[] references,
        (int Index, KVObject Spec)[] blocks)
    {
        using var source = new MemoryStream(entry.Read(64 * 1024 * 1024), writable: false);
        using var resource = new Resource { FileName = entry.Name };
        resource.Read(source);
        var modified = new HashSet<int>();
        foreach (var block in blocks)
        {
            var type = Text(block.Spec, "type");
            var operations = Values(block.Spec, "operations").ToArray();
            var indexes = Enumerable.Range(0, resource.Blocks.Count).Where(i =>
                (block.Index == -1 || i == block.Index) &&
                resource.Blocks[i] is BinaryKV3 && resource.Blocks[i].Type.ToString() == type).ToArray();
            if (indexes.Length == 0)
                throw new InvalidDataException($"找不到 {type} 块（索引 {block.Index}）。");
            foreach (var index in indexes)
            {
                var kv = (BinaryKV3)resource.Blocks[index];
                if (ApplyOperations(kv.Data, operations, 0))
                    modified.Add(index);
            }
        }
        foreach (var reference in references)
        {
            var oldPath = Text(reference, "target");
            var newPath = Text(reference, "replace");
            if (oldPath == "" || newPath == "")
                throw new InvalidDataException("资源重定向缺少路径。");
            if (oldPath == newPath)
                continue;
            for (var i = 0; i < resource.Blocks.Count; i++)
            {
                if (resource.Blocks[i] is BinaryKV3 kv && ReplaceReferences(kv.Data, oldPath, newPath))
                    modified.Add(i);
            }
            var external = resource.ExternalReferences;
            if (external != null)
            {
                for (var i = 0; i < external.ResourceRefInfoList.Count; i++)
                {
                    var previous = external.ResourceRefInfoList[i];
                    if (previous.Name == oldPath)
                    {
                        external.ResourceRefInfoList[i] = new() { Id = previous.Id, Name = newPath };
                        modified.Add(resource.Blocks.IndexOf(external));
                    }
                }
            }
        }
        if (modified.Count == 0)
            return entry;
        var output = RewriteBlocks(source.ToArray(), resource, modified);
        using (var reopened = new Resource { FileName = entry.Name })
            reopened.Read(new MemoryStream(output, writable: false));
        var location = Path.Combine(stage, $"patch-{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(location, output);
        return new(entry.Name, Crc32.HashToUInt32(output), Vpk.Inline, 0, (uint)output.Length, [], location, 0);
    }

    // 只重新序列化发生变化的块，沿用其他块的原字节，并重新计算块的偏移和长度。
    private static byte[] RewriteBlocks(byte[] original, Resource resource, HashSet<int> modified)
    {
        using var source = new BinaryReader(new MemoryStream(original, writable: false));
        var declared = source.ReadUInt32();
        var headerVersion = source.ReadUInt16();
        var resourceVersion = source.ReadUInt16();
        var blockTable = checked((int)source.ReadUInt32() + 8);
        var count = checked((int)source.ReadUInt32());
        if (count != resource.Blocks.Count || declared > original.Length)
            throw new InvalidDataException("资源块表不完整。");
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write(0u);
        writer.Write(headerVersion);
        writer.Write(resourceVersion);
        writer.Write(8u);
        writer.Write(count);
        output.SetLength(16L + 12L * count);
        output.Position = output.Length;
        for (var i = 0; i < count; i++)
        {
            source.BaseStream.Position = blockTable + i * 12L;
            var kind = source.ReadUInt32();
            var start = source.BaseStream.Position + source.ReadUInt32();
            var size = checked((int)source.ReadUInt32());
            while (output.Position % 16 != 0)
                writer.Write((byte)0);
            var newStart = output.Position;
            if (modified.Contains(i))
                resource.Blocks[i].Serialize(output);
            else
                output.Write(original.AsSpan(checked((int)start), size));
            var end = output.Position;
            output.Position = 16 + i * 12L;
            writer.Write(kind);
            writer.Write(checked((uint)(newStart - output.Position)));
            writer.Write(checked((uint)(end - newStart)));
            output.Position = end;
        }
        var dataEnd = output.Position;
        output.Write(original.AsSpan((int)declared));
        output.Position = 0;
        writer.Write(checked((uint)dataEnd));
        return output.ToArray();
    }

    private static bool ApplyOperations(KVObject root, KVObject[] operations, int depth)
    {
        if (depth > 32)
            throw new InvalidDataException("补丁操作嵌套过深。");
        var changed = false;
        foreach (var operation in operations)
        {
            if (Text(operation, "base") != "" || Values(operation, "attributes").Any())
                throw new NotSupportedException("暂不支持补丁中的 base 或 attributes。");
            var path = Text(operation, "path");
            var op = Text(operation, "op").ToLowerInvariant();
            var nested = Values(operation, "operations").ToArray();
            if (path == "" || op is not ("" or "set" or "add" or "remove"))
                throw new NotSupportedException($"不支持的键值操作：{op} {path}");
            var fields = path.Split('/');
            var node = root;
            foreach (var field in fields[..^1])
            {
                if (!node.TryGetValue(field, out var found))
                {
                    node = default!;
                    break;
                }
                node = found;
            }
            if (node == null || !node.IsCollection)
                continue;
            var leaf = fields[^1];
            var exists = node.TryGetValue(leaf, out var original);
            if (nested.Length > 0)
            {
                if (exists && original != null)
                    changed |= ApplyOperations(original, nested, depth + 1);
                continue;
            }
            if (op == "remove")
            {
                if (exists)
                {
                    node.Remove(leaf);
                    changed = true;
                }
                continue;
            }
            if (!exists && op != "add")
                continue;
            if (!operation.TryGetValue("value", out var value))
                throw new InvalidDataException($"补丁值缺失：{path}");
            node[leaf] = value;
            changed = true;
        }
        return changed;
    }

    private static bool ReplaceReferences(KVObject node, string search, string replacement)
    {
        var changed=false;
        var pending=new Stack<KVObject>();pending.Push(node);
        var seen=new HashSet<KVObject>(ReferenceEqualityComparer.Instance);
        while(pending.TryPop(out var current))
        {
            if(!current.IsCollection && !current.IsArray || !seen.Add(current))continue;
            var elements=current.Children.ToArray();
            KVObject[]? items=null;
            for(var i=0;i<elements.Length;i++)
            {
                var (name,value)=elements[i];
                if(value.ValueType==KVValueType.String && value.ToString()==search)
                {
                    var newValue=new KVObject(replacement){Flag=value.Flag};
                    if(current.IsArray)
                    {
                        items ??= elements.Select(pair=>pair.Value).ToArray();
                        items[i]=newValue;
                    }
                    else current[name!]=newValue;
                    changed=true;
                }
                else if(value.IsCollection||value.IsArray)pending.Push(value);
            }
            if(items!=null)
            {
                current.Clear();
                foreach(var entry in items)current.Add(entry);
            }
        }
        return changed;
    }

    private static int ReadIndex(KVObject obj, string key) => int.TryParse(Text(obj, key), out var index) ? index : -1;
    private static string Text(KVObject? node, string key) => node != null && node.TryGetValue(key, out var value) ? value.ToString() : "";
    private static IEnumerable<KVObject> Values(KVObject node, string key) => node.TryGetValue(key, out var value) ? value.Values : [];
    private static bool RegexMatch(string regex, string input) =>
        Regex.IsMatch(input, regex, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(120));
}
