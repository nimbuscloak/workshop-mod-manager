using System.Security.Cryptography;
using System.Text;
using WorkshopModManager;

internal static class StorageTransferChecks
{
    internal static void Run(string root, Func<WorkshopItem, string> createBaseline,
        Func<string, ulong, string, (string Name, byte[] Data)[], string> createMod)
    {
        var fixture = Directory.CreateDirectory(Path.Combine(root, "存储 测试")).FullName;
        var data = Path.Combine(fixture, "原数据");
        var workshop = Directory.CreateDirectory(Path.Combine(fixture, "fake-workshop")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(fixture, "外部导入")).FullName;
        var item = new WorkshopItem(166600, workshop, workshop, "104");
        var cache = Directory.CreateDirectory(Path.Combine(fixture, "旧缓存")).FullName;
        var installer = new Installer(data, _ => item, _ => { });
        installer.SetLocations(new(Path.Combine(fixture, "以前的基线"), cache));
        File.WriteAllText(Path.Combine(cache, "disposable-cache.txt"), "do not copy or delete");
        Directory.CreateDirectory(Path.Combine(data, "app-update-setup"));
        File.WriteAllText(Path.Combine(data, "app-update-setup", "sentinel"), "do not copy or delete");
        UpgradeRecords.Prepare(data, new Version("0.10.7"));
        var index = createBaseline(item);
        installer.Establish(item);
        var archived = installer.Read(item.Id).Baseline!;
        var a = createMod(outside, item.Id, "样例甲.vpkmod", [("fixture/one.txt", "one"u8.ToArray())]);
        var b = createMod(outside, item.Id, "样例乙.vpkmod", [("fixture/two.txt", "two"u8.ToArray())]);
        installer.Import(item, [a, b]);
        var legacyState = installer.Read(item.Id);
        legacyState.ArchivedBaselines.Add(archived);
        var keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(a.ToUpperInvariant())));
        var aTree = Path.Combine(data, item.Id.ToString(), "mods", keyHash, legacyState.ModBaselines[a].Fingerprint);
        Directory.CreateDirectory(aTree);
        var legacy = Path.Combine(aTree, Path.GetFileName(a));
        File.Copy(legacyState.PackageInfo[a].File, legacy);
        legacyState.PackageInfo[a] = legacyState.PackageInfo[a] with { File = legacy };
        legacyState.ModTags[a] = ["旧标签"];
        installer.Save(item.Id, legacyState);
        var upgradeRecord = Path.Combine(data, item.Id.ToString(), "state.json");
        var beforeUpgrade = File.ReadAllBytes(upgradeRecord);
        UpgradeRecords.Prepare(data, UpgradeRecords.CurrentVersion);
        Require(File.Exists(UpgradeRecords.BackupPath(data)) && File.ReadAllBytes(upgradeRecord).SequenceEqual(beforeUpgrade) &&
            installer.GetExplorerProjectModFile(item.Id, a) == legacy, "previous version preserved on upgrade");
        installer.ChangeMods(item, [a, b]);
        var workshopHash = ModVersions.Identify(index);
        var selected = installer.Read(item.Id);
        selected.Selected = [a];
        installer.Save(item.Id, selected);
        Require(MainWindow.CheckedInstalledMods(selected).SequenceEqual([a]), "batch uninstall uses checked installed keys only");
        Expect<IOException>(() => TestTransfer("仅切换阻断", DataTransferMode.SwitchOnly));
        var organized = installer.FlattenProjectMods(item.Id, CancellationToken.None);
        var flat = installer.Read(item.Id);
        Require(organized.Copied == 1 && Path.GetDirectoryName(flat.PackageInfo[a].File) == installer.ProjectModDirectory(item.Id) &&
            File.Exists(legacy) && flat.PackageInfo[a].OriginalFile == a &&
            flat.Installed?.Revisions?.Any(r => r.Key == a && r.Snapshot == flat.PackageInfo[a].File) == true &&
            ModVersions.Identify(index) == workshopHash && flat.ModTags[a].SequenceEqual(["旧标签"]),
            "0.10.7 hashed path rearranged per consent, stable key/tag/pin, workshop unmodified");

        var targetParent = Directory.CreateDirectory(Path.Combine(fixture, "新 数据盘")).FullName;
        var target = DataLocation.UnderParent(targetParent);
        Require(DataLocation.UnderParent(target) == target, "dedicated subfolder appended just once");

        var current = data;
        var originalFiles = Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories)
            .ToDictionary(p => p, ModVersions.Identify);
        var externalHash = ModVersions.Identify(a);
        var copyChecks = 0;
        void VerifyOld()
        {
            Require(current == data && originalFiles.All(p => ModVersions.Identify(p.Key) == p.Value) &&
                ModVersions.Identify(index) == workshopHash && ModVersions.Identify(a) == externalHash, "failed move leaves pointer, source, workshop and external original intact");
            copyChecks++;
        }
        using (var cancel = new CancellationTokenSource())
        {
            Expect<OperationCanceledException>(() => DataTransfer.Run(data, target, DataTransferMode.Copy, AppContext.BaseDirectory,
                p => current = p, cancel.Token, afterCopy: _ => cancel.Cancel(), rate: long.MaxValue));
            VerifyOld();
        }
        Expect<IOException>(() => DataTransfer.Run(data, target, DataTransferMode.Copy, AppContext.BaseDirectory,
            p => current = p, CancellationToken.None, afterCopy: to =>
            {
                var value = File.ReadAllBytes(to); value[0] ^= 1; File.WriteAllBytes(to, value);
            }, rate: long.MaxValue));
        VerifyOld();
        Directory.CreateDirectory(target);
        var sentinel = Path.Combine(target, "目标冲突.txt");
        File.WriteAllText(sentinel, "keep");
        Expect<IOException>(() => TestTransfer(target, DataTransferMode.Copy, absolute: true));
        Require(File.ReadAllText(sentinel) == "keep", "destination conflict not overwritten");
        VerifyOld();
        Expect<IOException>(() => TestTransfer(Path.Combine(data, "nested"), DataTransferMode.Copy, absolute: true));
        VerifyOld();
        Expect<IOException>(() => TestTransfer(Path.Combine(AppContext.BaseDirectory, "bad"), DataTransferMode.Copy, absolute: true));
        VerifyOld();
        var tokenBefore = File.ReadAllBytes(upgradeRecord);
        var orphan = Path.Combine(fixture, "迁移后未提交");
        Expect<IOException>(() => DataTransfer.Run(data, orphan, DataTransferMode.Copy, AppContext.BaseDirectory,
            _ => throw new IOException("pointer write failure"), CancellationToken.None, rate: long.MaxValue));
        VerifyOld();
        Require(File.Exists(Path.Combine(orphan, item.Id.ToString(), "state.json")), "publication failure leaves a validated but inactive copy");

        var activated = Path.Combine(fixture, "已迁移");
        DataTransfer.Run(data, activated, DataTransferMode.Copy, AppContext.BaseDirectory,
            p => current = p, CancellationToken.None, rate: long.MaxValue);
        var rebound = new Installer(activated, _ => item, _ => { });
        var moved = rebound.Read(item.Id);
        Require(current == activated && moved.Installed?.Mods.Length == 2 && moved.Selected.SequenceEqual([a]) &&
            moved.PackageInfo[a].OriginalFile == a && moved.Baseline?.Target == workshop &&
            moved.Baseline?.Snapshot == moved.ArchivedBaselines.Single().Snapshot &&
            moved.Baseline!.Snapshot.StartsWith(activated, StringComparison.OrdinalIgnoreCase) &&
            ModVersions.Identify(moved.Baseline.Snapshot) == moved.Baseline.IndexId &&
            moved.Installed.Revisions!.All(r => r.Snapshot.StartsWith(activated, StringComparison.OrdinalIgnoreCase) &&
                ModVersions.Identify(r.Snapshot) == r.Fingerprint) &&
            moved.ModBaselines[a] == flat.ModBaselines[a] && File.ReadAllBytes(upgradeRecord).SequenceEqual(tokenBefore) &&
            File.Exists(archived.Snapshot) && !Directory.Exists(Path.Combine(activated, "app-update-setup")) &&
            !File.Exists(Path.Combine(activated, "cache", "disposable-cache.txt")) && File.Exists(Path.Combine(cache, "disposable-cache.txt")),
            "main migration preserves trusted history, independent baseline, pins, data and actual external inputs");
        rebound.ChangeMods(item, MainWindow.CheckedInstalledMods(moved), remove: true);
        Require(rebound.Read(item.Id).Installed!.Mods.SequenceEqual([b]), "one batch removes only checked installed item");
        var all = rebound.Read(item.Id); all.Selected = [b]; rebound.Save(item.Id, all);
        rebound.ChangeMods(item, MainWindow.CheckedInstalledMods(all), remove: true);
        Require(rebound.Read(item.Id).Installed == null, "final batch uninstall restores workshop");

        var advancedBase = Path.Combine(fixture, "高级 基线");
        var advancedCache = Path.Combine(fixture, "高级 缓存");
        var advancedOriginal = rebound.Read(item.Id).Baseline!.Snapshot;
        rebound.ChangeAuxiliaryFolders(new(advancedBase, advancedCache), true, CancellationToken.None);
        var another = new Installer(activated, _ => item, _ => { });
        var translated = another.Read(item.Id).Baseline!;
        Require(translated.Snapshot.StartsWith(advancedBase, StringComparison.OrdinalIgnoreCase) &&
            ModVersions.Identify(translated.Snapshot) == translated.IndexId && File.Exists(advancedOriginal),
            "advanced indexed migration is atomically visible and preserves source snapshot");
        another.ChangeAuxiliaryFolders(new(Path.Combine(fixture, "仅以后"), advancedCache), false, CancellationToken.None);
        Require(another.Read(item.Id).Baseline!.Snapshot == translated.Snapshot, "advanced future-only does not invalidate existing baseline");
        var emptyOld = Directory.CreateDirectory(Path.Combine(fixture, "空源")).FullName;
        var emptyNew = Path.Combine(fixture, "空切换");
        DataTransfer.Run(emptyOld, emptyNew, DataTransferMode.SwitchOnly, AppContext.BaseDirectory,
            p => current = p, CancellationToken.None, rate: long.MaxValue);
        Require(current == emptyNew && Directory.Exists(emptyOld) && Directory.Exists(emptyNew) &&
            !Directory.EnumerateFileSystemEntries(emptyNew).Any(), "only switch creates empty destination without copying");
        Console.WriteLine($"PASS · 0.10.7 upgrade / flat archive / copy and verified SHA / {copyChecks} failure and cancellation guards / separate cache / existing pins / batch / native advanced config.");

        void TestTransfer(string targetName, DataTransferMode mode, bool absolute = false) =>
            DataTransfer.Run(data, absolute ? targetName : Path.Combine(fixture, targetName), mode, AppContext.BaseDirectory,
                _ => throw new InvalidOperationException("pointer cannot publish in this failing case"), CancellationToken.None,
                rate: long.MaxValue);
    }

    private static void Require(bool ok, string message) { if (!ok) throw new Exception(message); }
    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Failure was not enforced: " + typeof(T).Name);
    }
}

