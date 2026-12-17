using System.Security.Cryptography;

namespace WorkshopModManager;

// 支持的 VPKMOD 包头没有通用版本号。用内容摘要识别版次，文件大小和修改时间只用于轻量提示。
internal static class ModVersions
{
    public static string Identify(string path)
    {
        using var file = File.OpenRead(path);
        return Identify(file);
    }

    public static string Identify(Stream file) => Convert.ToHexString(SHA256.HashData(file));

    public static string CopySnapshot(string source, string destination, Action<long>? progress = null)
    {
        using var input = File.OpenRead(source);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            int count;
            while ((count = input.Read(buffer)) > 0)
            {
                output.Write(buffer, 0, count);
                progress?.Invoke(count);
                hash.AppendData(buffer, 0, count);
            }
            output.Flush(flushToDisk: true);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    public static string Short(string fingerprint) => fingerprint[..Math.Min(12, fingerprint.Length)].ToLowerInvariant();

}
