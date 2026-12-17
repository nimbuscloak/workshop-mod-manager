using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;

namespace WorkshopModManager;

internal enum PackageIntegrity { Match, Mismatch, Missing, Unreadable, NoBaseline }
internal sealed record PackageAudit(PackageIntegrity State, string File, ModFileBaseline? Expected, string? Actual,
    long? Bytes, DateTimeOffset Time, string? Detail)
{
    public string Label => State switch
    {
        PackageIntegrity.Match => "内容一致", PackageIntegrity.Mismatch => "内容不符",
        PackageIntegrity.Missing => "文件缺失", PackageIntegrity.NoBaseline => "无登记基线", _ => "无法读取"
    };
    public string Summary => $"上次实测 {Time.LocalDateTime:HH:mm:ss} · {Label}";
    public string Details => $"{Summary}\n文件：{File}\n登记 SHA-256：{Expected?.Fingerprint ?? "无"}\n实测 SHA-256：{Actual ?? "未取得"}\n实际大小：{Bytes?.ToString("N0") ?? "未知"} 字节\n{Detail}";
}

public sealed partial class Installer
{
    internal const long AuditBytesPerSecond = 8 * 1024 * 1024;
    internal static readonly SemaphoreSlim PackageIoLane = new(1,1);

    // Keep cumulative throughput within rate, with one stream and a cancellation point between read blocks.
    internal static string HashForAudit(Stream source, CancellationToken cancel, Action<long>? progress, long rate)
    {
        if(rate <= 0) throw new ArgumentOutOfRangeException(nameof(rate));
        var buffer=ArrayPool<byte>.Shared.Rent(128*1024);
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var watch=Stopwatch.StartNew();long bytes=0;
        try
        {
            while(true)
            {
                cancel.ThrowIfCancellationRequested();
                var n=source.Read(buffer,0,128*1024);if(n==0)break;
                sha.AppendData(buffer,0,n);bytes+=n;
                var remaining=TimeSpan.FromSeconds((double)bytes/rate)-watch.Elapsed;
                if(remaining>TimeSpan.Zero && cancel.WaitHandle.WaitOne(remaining))cancel.ThrowIfCancellationRequested();
                progress?.Invoke(bytes);
            }
            cancel.ThrowIfCancellationRequested();
            return Convert.ToHexString(sha.GetHashAndReset());
        }
        finally{ArrayPool<byte>.Shared.Return(buffer);}
    }

    // No migration, refresh, import or Save here. Never use the directory or filename as the expected hash.
    internal PackageAudit AuditPackage(ulong id, ProjectState state, string key, CancellationToken cancel = default, Action<long,long>? progress = null, IReadOnlySet<string>? knownImported = null)
    {
        cancel.ThrowIfCancellationRequested();
        var mod = ModCatalog.Info(state, key);
        var file = mod?.File ?? "";
        state.ModBaselines.TryGetValue(key, out var baseline);
        PackageAudit Result(PackageIntegrity value, string? hash = null, long? size = null, string? detail = null) =>
            new(value, file, baseline, hash, size, DateTimeOffset.Now, detail);
        if (!(knownImported?.Contains(key) ?? state.Imported.Contains(key, StringComparer.OrdinalIgnoreCase)) || mod == null)
            return Result(PackageIntegrity.NoBaseline, detail:"没有登记项目副本；不会读取导入时的外部原件。");
        PackageIoLane.Wait(cancel);
        try
        {
            if (!modFiles.IsAuditLocation(id,key,file)) return Result(PackageIntegrity.Unreadable, detail:"不是本项目管理的包路径。");
            modFiles.ValidateReadablePath(id,file);
            using var stream = new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read,131072,FileOptions.SequentialScan);
            var bytes = stream.Length;
            var hash = HashForAudit(stream,cancel,progress == null ? null : count => progress(count,bytes),AuditBytesPerSecond);
            if (baseline?.Fingerprint is not { Length: 64 } expected || !expected.All(Uri.IsHexDigit) || baseline.Size < 0)
                return Result(PackageIntegrity.NoBaseline,hash,bytes,"已读取实际文件，没有可用于比较的独立基线。");
            return Result(bytes == baseline.Size && string.Equals(hash,expected,StringComparison.OrdinalIgnoreCase)
                ? PackageIntegrity.Match : PackageIntegrity.Mismatch,hash,bytes);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { return Result(PackageIntegrity.Missing,detail:ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        { return Result(PackageIntegrity.Unreadable,detail:ex.Message); }
        finally { PackageIoLane.Release(); }
    }
}
