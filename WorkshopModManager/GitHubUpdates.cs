using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.IO.Compression;

namespace WorkshopModManager;

// 保存 GitHub 发布源，以及用户跳过或暂缓提醒的版本。
internal sealed record UpdatePreferences(string Repository = "", string? Skipped = null, string? Deferred = null,
    DateTimeOffset? RemindAfter = null)
{
    private static string FilePath(string data) => Path.Combine(data, "app-updates.json");

    public static UpdatePreferences Load(string data) => File.Exists(FilePath(data))
        ? JsonSerializer.Deserialize<UpdatePreferences>(File.ReadAllText(FilePath(data))) ?? new()
        : new(DefaultRepository);

    private static string DefaultRepository => typeof(UpdatePreferences).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
        .Cast<System.Reflection.AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key == "UpdateRepository")?.Value ?? "";

    public void Save(string data)
    {
        var path = FilePath(data);
        File.WriteAllText(path + ".pending", JsonSerializer.Serialize(this));
        File.Move(path + ".pending", path, overwrite: true);
    }
}

internal sealed record AvailableUpdate(string Tag, Version Version, string Notes, Uri Page, Uri Download, long Length, byte[] Digest);

internal static class GitHubUpdates
{
    public const string SetupName = "WorkshopModManager-Setup-x64.exe";
    public const string PortableFolder = "WorkshopModManager-Windows-x64";
    public const string FileList = "program-files.txt";
    public const string StageName = ".workshop-mod-update";
    public const string HelperName = "Updater.exe";
    public const string InstalledMarker = "installed-build.marker";
    private const long MaxDownload = 300L * 1024 * 1024;
    private const long MaxExpanded = 800L * 1024 * 1024;
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(20),
        DefaultRequestHeaders = { UserAgent = { new("WorkshopModManager", "1.0") } }
    };

    public static string NormalizeRepository(string value)
    {
        const string prefix = "https://github.com/";
        value = value.Trim().TrimEnd('/');
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            value = value[prefix.Length..];
        if (value.Length != 0 && !Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9_.-]{1,100}\z")
            || value.EndsWith("/.", StringComparison.Ordinal) || value.EndsWith("/..", StringComparison.Ordinal))
            throw new ArgumentException("请输入公开仓库的 GitHub 链接，或填写「账号/仓库名」。");
        return value;
    }

    // 查询正式发布版本，并根据当前是安装版还是免安装版选择对应的发布文件。
    public static async Task<AvailableUpdate?> Check(string repository, Version current, bool installed,
        CancellationToken cancel, HttpClient? client = null)
    {
        repository = NormalizeRepository(repository);
        if (repository.Length == 0)
            return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repository}/releases/latest");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await (client ?? Client).SendAsync(request, cancel).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new InvalidOperationException("找不到公开仓库或该仓库尚未发布正式版。");
        response.EnsureSuccessStatusCode();
        var release = await JsonSerializer.DeserializeAsync<Release>(
            await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false), cancellationToken: cancel).ConfigureAwait(false);
        if (release?.Tag is not { } tag || release.Draft || release.Prerelease)
            return null;
        if (!Regex.IsMatch(tag, @"\Av?[0-9]+\.[0-9]+\.[0-9]+\z") ||
            !Version.TryParse(tag.TrimStart('v'), out var version))
            throw new InvalidDataException("正式版本号应采用 v1.2.3 格式。");
        if (version.CompareTo(new Version(current.Major, current.Minor, Math.Max(0, current.Build))) <= 0)
            return null;
        var name = installed ? SetupName : PortableFolder + ".zip";
        var page = new Uri($"https://github.com/{repository}/releases/tag/{tag}");
        var download = new Uri($"https://github.com/{repository}/releases/download/{tag}/{name}");
        var asset = release.Assets?.SingleOrDefault(item => item.Name == name);
        if (asset?.Url == null || !download.AbsoluteUri.Equals(asset.Url, StringComparison.OrdinalIgnoreCase) ||
            asset.Size <= 0 || asset.Size > MaxDownload || asset.Digest == null ||
            !Regex.IsMatch(asset.Digest, @"\Asha256:[0-9a-fA-F]{64}\z"))
            throw new InvalidDataException($"该版本缺少可校验的发布文件 {name}。");
        return new(tag, version, release.Notes ?? "", page, download, asset.Size, Convert.FromHexString(asset.Digest[7..]));
    }

    // 下载到暂存文件，同时计算 SHA-256，结束后与发布记录中的大小和摘要核对。
    public static async Task Download(AvailableUpdate update, string path, IProgress<int>? progress,
        CancellationToken cancel, HttpClient? client = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var token = deadline.Token;
        var current = update.Download;
        for (var redirects = 0; redirects <= 4; redirects++)
        {
            using var response = await (client ?? Client).GetAsync(current, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                current = new Uri(current, location);
                if (current.Scheme != Uri.UriSchemeHttps || !current.IsDefaultPort || current.UserInfo.Length != 0 ||
                    current.IdnHost is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                    throw new InvalidDataException("更新下载被重定向至未识别的地址。");
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != update.Length)
                throw new InvalidDataException("更新文件长度与发布记录不符。");
            await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            long received = 0;
            int lastPercent = -1;
            int read;
            while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                received += read;
                if (received > update.Length)
                    throw new InvalidDataException("更新文件超过发布记录的长度。");
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                var percent = (int)(received * 100 / update.Length);
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    progress?.Report(percent);
                }
            }
            if (received != update.Length || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), update.Digest))
                throw new InvalidDataException("更新文件的 SHA-256 与 GitHub 发布记录不符。");
            return;
        }
        throw new InvalidDataException("更新下载重定向次数过多。");
    }

    // 免安装包先解压到暂存目录。清单和版本核对通过后，更新器才会替换程序文件。
    public static void ExtractPortable(string archive, string payload, Version expected, CancellationToken cancel)
    {
        using var zip = ZipFile.OpenRead(archive);
        var prefix = PortableFolder + "/";
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            cancel.ThrowIfCancellationRequested();
            if (entry.FullName == prefix)
                continue;
            if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal))
                throw new InvalidDataException("免安装更新包目录无效。");
            var relative = entry.FullName[prefix.Length..];
            var path = ManagedPath(payload, relative);
            if (!files.Add(relative) || entry.Length < 0 || entry.Length > MaxExpanded - total)
                throw new InvalidDataException("免安装更新包存在重复文件或解压体积过大。");
            total += entry.Length;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            entry.ExtractToFile(path);
        }
        var listed = File.ReadAllLines(Path.Combine(payload, FileList));
        if (!files.SetEquals(listed) || files.Contains(InstalledMarker) || !files.Contains(HelperName) ||
            !files.Contains("WorkshopModManager.exe"))
            throw new InvalidDataException("免安装更新包的程序文件清单不符。");
        var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(payload, "WorkshopModManager.exe"));
        if (new Version(version.FileMajorPart, version.FileMinorPart, version.FileBuildPart) != expected)
            throw new InvalidDataException("免安装包内程序版本与发布版本不符。");
    }

    // ZIP 路径必须是暂存目录内的相对文件名，并遵守 Windows 的文件名限制。
    private static string ManagedPath(string root, string relative)
    {
        if (relative.Split('/').Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
            part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            Regex.IsMatch(part, @"\A(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(?:\.|\z)", RegexOptions.IgnoreCase)) ||
            relative.Split('/')[0].Equals(StageName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新包包含无效的程序文件路径。");
        return Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
    }

    private sealed record Release(
        [property: JsonPropertyName("tag_name")] string? Tag,
        [property: JsonPropertyName("body")] string? Notes,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("prerelease")] bool Prerelease,
        [property: JsonPropertyName("assets")] Asset[]? Assets);

    private sealed record Asset(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("browser_download_url")] string? Url,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("digest")] string? Digest);
}
