using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WorkshopModManager;

// 用模拟的 GitHub 响应验证发布版本、下载校验和压缩包路径保护。
internal static class UpdateChecks
{
    public static async Task Run(string root)
    {
        const string repo = "owner/publisher";
        const string tag = "v0.6.0";
        const string payload = "a fixture release asset";
        var bytes = Encoding.UTF8.GetBytes(payload);
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        var portable = GitHubUpdates.PortableFolder + ".zip";
        object Asset(string name) => new
        {
            name,
            browser_download_url = $"https://github.com/{repo}/releases/download/{tag}/{name}",
            size = bytes.Length,
            digest = "sha256:" + digest
        };
        var metadata = JsonSerializer.Serialize(new
        {
            tag_name = tag,
            body = "Notes",
            assets = new[] { Asset(portable), Asset(GitHubUpdates.SetupName) }
        });
        var current = new Version(0, 5, 0, 0);
        using var client = new HttpClient(new FakeHandler(request =>
            request.RequestUri!.Host == "api.github.com"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(metadata) }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }));
        var update = await GitHubUpdates.Check("https://github.com/" + repo + "/", current, false, default, client)
            ?? throw new Exception("No update returned.");
        Check(update.Version == new Version(0, 6, 0) && update.Notes == "Notes" && update.Download.AbsolutePath.EndsWith(portable));
        var setup = await GitHubUpdates.Check(repo, current, true, default, client);
        Check(setup?.Download.AbsolutePath.EndsWith(GitHubUpdates.SetupName) == true);
        Check(await GitHubUpdates.Check(repo, new Version(0, 6, 0, 0), false, default, client) == null);
        var download = Path.Combine(root, "github-release.zip");
        await GitHubUpdates.Download(update, download, null, default, client);
        Check(File.ReadAllText(download) == payload);
        await Reject(async () => await GitHubUpdates.Download(update with { Digest = new byte[32] },
            Path.Combine(root, "wrong-digest.zip"), null, default, client));
        using var redirect = new HttpClient(new FakeHandler(_ => new(HttpStatusCode.Redirect)
        {
            Headers = { Location = new Uri("https://other.example/asset") }
        }));
        await Reject(() => GitHubUpdates.Download(update, Path.Combine(root, "unexpected-host.zip"), null, default, redirect));
        var zipPath = Path.Combine(root, "traversal.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            zip.CreateEntry(GitHubUpdates.PortableFolder + "/../outside.exe");
        await Reject(() =>
        {
            GitHubUpdates.ExtractPortable(zipPath, Path.Combine(root, "extracted"), update.Version, default);
            return Task.CompletedTask;
        });
        Check(!File.Exists(Path.Combine(root, "outside.exe")));
        Console.WriteLine("PASS · GitHub release selection, verified download, rejected redirects and ZIP traversal.");
    }

    private static void Check(bool value)
    {
        if (!value)
            throw new Exception("GitHub release test assertion failed.");
    }

    private static async Task Reject(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidDataException) { return; }
        throw new Exception("An unsafe release was accepted.");
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
