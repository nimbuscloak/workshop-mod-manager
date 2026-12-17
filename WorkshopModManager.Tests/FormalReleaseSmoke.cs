using System.Net;
using System.Text.Json;
using WorkshopModManager;

internal static class FormalReleaseSmoke
{
    internal static async Task Run(string root, Func<WorkshopItem, string> createOriginal,
        Func<string, ulong, string, (string Name, byte[] Data)[], string> createMod)
    {
        StorageStartupSmoke.Run(root);
        await VerifyVersionSelection();
        Require(UpgradeRecords.CurrentVersion.ToString(3) == "1.0.0", "formal assembly version");

        var fixture = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
        var selectedData = Directory.CreateDirectory(Path.Combine(fixture, "保留的程序数据")).FullName;
        var game = Directory.CreateDirectory(Path.Combine(fixture, "synthetic workshop")).FullName;
        var imports = Directory.CreateDirectory(Path.Combine(fixture, "synthetic imports")).FullName;
        var item = new WorkshopItem(918001, game, game, "101");
        var basisIndex = createOriginal(item);
        var original = File.ReadAllBytes(basisIndex);
        var first = createMod(imports, item.Id, "alpha.vpkmod", [("sample/alpha.txt", "alpha"u8.ToArray())]);
        var second = createMod(imports, item.Id, "beta.vpkmod", [("sample/beta.txt", "beta"u8.ToArray())]);
        new StorageSettings(Path.Combine(fixture, "原有 自选基线"), Path.Combine(fixture, "原有 自选缓存")).Save(selectedData);
        UpgradeRecords.Prepare(selectedData, new Version(0, 10, 8));
        var manager = new Installer(selectedData, _ => item, _ => {});
        manager.Establish(item);
        manager.Import(item, [first, second]);
        manager.ChangeMods(item, [first, second]);
        var installation = manager.Read(item.Id);
        installation.Selected = [first];
        installation.ModTags[first] = ["Sample tag"];
        manager.Save(item.Id, installation);
        var settingsBefore = File.ReadAllBytes(Path.Combine(selectedData, "settings.json"));
        var stateFile = Path.Combine(selectedData, item.Id.ToString(), "state.json");
        var stateBefore = File.ReadAllBytes(stateFile);
        UpgradeRecords.Prepare(selectedData, UpgradeRecords.CurrentVersion);
        var updated = new Installer(selectedData, _ => item, _ => {});
        var state = updated.Read(item.Id);
        Require(File.ReadAllBytes(Path.Combine(selectedData, "settings.json")).SequenceEqual(settingsBefore) &&
            File.ReadAllBytes(stateFile).SequenceEqual(stateBefore) && File.Exists(UpgradeRecords.BackupPath(selectedData)) &&
            state.Installed?.Revisions?.Length == 2 && state.ModTags[first].SequenceEqual(["Sample tag"]) &&
            updated.Locations == manager.Locations &&
            File.ReadAllText(Path.Combine(selectedData, "app-version")).Trim() == "1.0.0",
            "0.10.8 stored settings, selected root, labels and pins kept across upgrade");

        var toRemove = MainWindow.CheckedInstalledMods(state);
        Require(toRemove.SequenceEqual([first]), "only the checked mod is batched for removal");
        updated.ChangeMods(item, toRemove, remove: true);
        var current = new Vpk(basisIndex);
        Require(!current.Entries.ContainsKey("sample/alpha.txt") && current.Entries.ContainsKey("sample/beta.txt"),
            "partial removal preserves the other mod");
        updated.ChangeMods(item, [second], remove: true);
        Require(updated.Read(item.Id).Installed == null && File.ReadAllBytes(basisIndex).SequenceEqual(original),
            "last removal restores the original synthetic workshop index");
        Console.WriteLine("PASS · 0.10.8 → 1.0.0 data version and chosen storage, tags, installed revisions, checked-subset removal and full restoration in a generated fixture.");
    }

    private static async Task VerifyVersionSelection()
    {
        const string repository = "example/project";
        const string tag = "v1.0.0";
        const string setup = "WorkshopModManager-Setup-x64.exe";
        const string portable = "WorkshopModManager-Windows-x64.zip";
        object Asset(string name) => new
        {
            name, size = 200, digest = $"sha256:{new string('b', 64)}",
            browser_download_url = $"https://github.com/{repository}/releases/download/{tag}/{name}"
        };
        var fixture = JsonSerializer.Serialize(new { tag_name = tag, assets = new[] { Asset(setup), Asset(portable) } });
        using var client = new HttpClient(new InMemoryRelease(fixture));
        var newerInstall = await GitHubUpdates.Check(repository, new Version(0, 10, 8, 0), true, default, client);
        var newerPortable = await GitHubUpdates.Check(repository, new Version(0, 10, 8, 0), false, default, client);
        var same = await GitHubUpdates.Check(repository, new Version(1, 0, 0, 0), true, default, client);
        Require(newerInstall?.Version.ToString() == "1.0.0" && newerInstall.Download.AbsolutePath.EndsWith("/" + setup) &&
            newerPortable?.Version.ToString() == "1.0.0" && newerPortable.Download.AbsolutePath.EndsWith("/" + portable) && same == null,
            "formal release correctly compares development and formal versions and selects both exact asset names");
        Console.WriteLine("PASS · in-memory release metadata: 0.10.8 sees v1.0.0; 1.0.0 does not reinstall itself; canonical setup and portable names preserved. No network used.");
    }

    private sealed class InMemoryRelease(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Formal release smoke: " + message);
    }
}

