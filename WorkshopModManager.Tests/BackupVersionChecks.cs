using WorkshopModManager;

internal static class ModFileBaselineChecks
{
    public static void Run(string testRoot, Func<WorkshopItem, string> createBaseline,
        Func<string, ulong, string, (string Name, byte[] Data)[], string> createMod)
    {
        var root = Directory.CreateDirectory(Path.Combine(testRoot, "mod file baseline checks")).FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "fixture content")).FullName;
        var item = new WorkshopItem(41001, game, game, "fixture-v1");
        var index = createBaseline(item);
        var installer = new Installer(Path.Combine(root, "store"), _ => item, _ => { });
        installer.Establish(item);

        string Write(string folder, byte[] value) => createMod(Directory.CreateDirectory(Path.Combine(root, folder)).FullName,
            item.Id, "version-check.vpkmod", [("fixture/value.txt", value)]);
        bool InstalledBytes(ReadOnlySpan<byte> expected) =>
            new Vpk(index).Entries["fixture/value.txt"].Read(100).AsSpan().SequenceEqual(expected);

        var original = Write("sources", "ABCD"u8.ToArray());
        var candidate = Write("candidate", "WXYZ"u8.ToArray());
        var stale = Write("stale review", "WXYZ"u8.ToArray());
        installer.Import(item, [original]);
        var initial = installer.Read(item.Id);
        var first = ModCatalog.Source(initial, original);
        Require(first != original && installer.HasModBaseline(item.Id, initial, original) &&
            initial.ModBaselines[original].Fingerprint == ModVersions.Identify(original) &&
            File.ReadAllBytes(first).AsSpan().SequenceEqual(File.ReadAllBytes(original)), "import copies all bytes and records SHA");

        var moved = original + ".moved";
        File.Move(original, moved);
        Require(installer.InspectModBaseline(item.Id, original).Candidate.File == first, "inspect uses project file only");
        installer.ChangeMods(item, [original]);
        Require(InstalledBytes("ABCD"u8), "install works even when original is moved");
        Expect<InvalidOperationException>(() => installer.DeleteMod(item.Id, original));

        var preview = installer.InspectModBaseline(item.Id, original, stale);
        var time = File.GetLastWriteTimeUtc(stale);
        Require(new FileInfo(moved).Length == new FileInfo(stale).Length, "equally sized test archive");
        File.Copy(moved, stale, overwrite: true);
        File.SetLastWriteTimeUtc(stale, time);
        Expect<IOException>(() => installer.RebuildModBaseline(item.Id, original, preview));
        Require(ModCatalog.Source(installer.Read(item.Id), original) == first && InstalledBytes("ABCD"u8), "stale preview changes nothing");

        installer.RebuildModBaseline(item.Id, original, installer.InspectModBaseline(item.Id, original, candidate));
        var updated = installer.Read(item.Id);
        var second = ModCatalog.Source(updated, original);
        Require(second != first && File.Exists(first) && File.Exists(second) && InstalledBytes("ABCD"u8),
            "rebuild updates the active copy without changing the installed bytes");

        time = File.GetLastWriteTimeUtc(second);
        File.Copy(moved, second, overwrite: true);
        File.SetLastWriteTimeUtc(second, time);
        installer.ChangeMods(item, [original], remove: true);
        Require(installer.Read(item.Id).Installed == null && !File.Exists(first) && File.Exists(second) &&
            !new Vpk(index).Entries.ContainsKey("fixture/value.txt"),
            "uninstall restores the workshop baseline even when the current package differs");
        Expect<InvalidDataException>(() => installer.ChangeMods(item, [original]));
        Require(installer.Read(item.Id).Installed == null, "strong hash rejects same-size same-time changed file");

        installer.RebuildModBaseline(item.Id, original, installer.InspectModBaseline(item.Id, original, candidate));
        var repairedCopy = ModCatalog.Source(installer.Read(item.Id), original);
        Require(File.ReadAllBytes(repairedCopy).AsSpan().SequenceEqual(File.ReadAllBytes(candidate)) && repairedCopy != second,
            "choosing the original verified version switches registration to a fresh verified copy, with no overwrite");
        File.Copy(moved, repairedCopy, overwrite: true);
        // Explicitly accepting the changed project file requires no reference to the external original.
        installer.RebuildModBaseline(item.Id, original, installer.InspectModBaseline(item.Id, original));
        var repaired = ModCatalog.Source(installer.Read(item.Id), original);
        installer.ChangeMods(item, [original]);
        Require(InstalledBytes("ABCD"u8), "rebuilding directly from project bytes permits the verified version");
        installer.ChangeMods(item, [original], remove: true);
        installer.DeleteMod(item.Id, original);
        Require(!File.Exists(repaired) && File.Exists(moved) && File.Exists(candidate) &&
            !installer.Read(item.Id).Imported.Contains(original), "delete removes only the owned copy and registration");
        FriendlyPaths(testRoot, createBaseline, createMod);
        Console.WriteLine("PASS · project Mod copy, individual baseline, pinned installed version, rebuild and safe deletion.");
    }

    private static void FriendlyPaths(string testRoot, Func<WorkshopItem, string> createBaseline,
        Func<string, ulong, string, (string Name, byte[] Data)[], string> createMod)
    {
        var root = Directory.CreateDirectory(Path.Combine(testRoot, "names")).FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var item = new WorkshopItem(41997, game, game, "fixture-v1");
        var index = createBaseline(item);
        var installer = new Installer(Path.Combine(root, "store"), _ => item, _ => { });
        installer.Establish(item);

        string Package(string folder, string name, string body) =>
            createMod(Directory.CreateDirectory(Path.Combine(root, folder)).FullName, item.Id,
                name, [("fixture/names.txt", System.Text.Encoding.UTF8.GetBytes(body))]);
        const string sameName = "中文 同名.VPKMOD";
        var a = Package("left", sameName, "alpha");
        var b = Package("right", sameName, "bravo");
        installer.Import(item, [a, b]);
        var state = installer.Read(item.Id);
        var first = installer.GetExplorerProjectModFile(item.Id, a);
        var second = installer.GetExplorerProjectModFile(item.Id, b);
        Require(first != second && Path.GetFileName(first) == sameName && Path.GetFileName(second) == "中文 同名 (2).VPKMOD" &&
            ModVersions.Identify(first) != ModVersions.Identify(second) &&
            Path.GetDirectoryName(first) == installer.ProjectModDirectory(item.Id) &&
            Path.GetDirectoryName(second) == installer.ProjectModDirectory(item.Id) &&
            Directory.GetDirectories(installer.ProjectModDirectory(item.Id)).Length == 0 &&
            ModVersions.Identify(first) == state.ModBaselines[a].Fingerprint,
            "same original basename receives a readable suffix without nesting or overwriting");

        var original = Package("old source", "旧 包.vpkmod", "old order");
        var source102 = Package("102 source", "旧版 二.vpkmod", "point two");
        var fallbackSource = Package("no reference", "来自包头 标题.vpkmod", "title");
        var oldDigest = ModVersions.Identify(original);
        var newOldDigest = ModVersions.Identify(source102);
        var fallbackDigest = ModVersions.Identify(fallbackSource);
        var legacyFolder = Directory.CreateDirectory(Path.Combine(installer.Storage, item.Id.ToString(), "packages")).FullName;
        var firstLegacyFile = Path.Combine(legacyFolder, oldDigest + ".vpkmod");
        var fallbackLegacy = Path.Combine(legacyFolder, fallbackDigest + ".vpkmod");
        var keyHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(source102.ToUpperInvariant())));
        var v102 = Directory.CreateDirectory(Path.Combine(installer.Storage, item.Id.ToString(), "mods", keyHash)).FullName;
        var secondLegacyFile = Path.Combine(v102, newOldDigest + ".vpkmod");
        File.Copy(original, firstLegacyFile);
        File.Copy(source102, secondLegacyFile);
        File.Copy(fallbackSource, fallbackLegacy);
        const string unknownKey = "legacy-mod-without-origin";
        state.Imported.AddRange([original, source102, unknownKey]);
        state.PackageInfo[original] = ModPackage.Read(firstLegacyFile) with { OriginalFile = original };
        state.PackageInfo[source102] = ModPackage.Read(secondLegacyFile) with { OriginalFile = source102 };
        state.PackageInfo[unknownKey] = ModPackage.Read(fallbackLegacy);
        var originalBaseline = new ModFileBaseline(newOldDigest, state.PackageInfo[source102].Size);
        state.ModBaselines[source102] = originalBaseline;
        installer.Save(item.Id, state);
        File.Move(original, original + ".moved");
        File.Move(source102, source102 + ".moved");

        installer.ChangeMods(item, [original]);
        var before = installer.Read(item.Id).Installed!;
        var indexBefore = File.ReadAllBytes(index);
        Require(before.Revisions!.Single().Snapshot == firstLegacyFile, "legacy full file remains a working installation input");

        Require(installer.GetExplorerProjectModFile(item.Id, original) == firstLegacyFile &&
            installer.GetExplorerProjectModFile(item.Id, source102) == secondLegacyFile,
            "show in Explorer is read-only and accepts older managed layouts");
        var organized = installer.FlattenProjectMods(item.Id, CancellationToken.None);
        var after = installer.Read(item.Id);
        var promoted102 = installer.GetExplorerProjectModFile(item.Id, source102);
        Require(Path.GetFileName(promoted102) == "旧版 二.vpkmod" &&
            Path.GetDirectoryName(promoted102) == installer.ProjectModDirectory(item.Id) &&
            File.Exists(firstLegacyFile) && File.Exists(secondLegacyFile) && File.Exists(fallbackLegacy) &&
            !after.ModBaselines.ContainsKey(unknownKey) && after.ModBaselines[source102] == originalBaseline &&
            after.Installed!.Revisions!.Single().Fingerprint == oldDigest &&
            ModVersions.Identify(after.Installed.Revisions!.Single().Snapshot) == oldDigest &&
            organized.Copied >= 1 && organized.Skipped >= 1 &&
            File.ReadAllBytes(index).AsSpan().SequenceEqual(indexBefore), "explicit layout migration verifies copies, preserves known hashes and never trusts a missing baseline");
        installer.ChangeMods(item, [original], remove: true);
        Require(File.Exists(firstLegacyFile) && File.Exists(secondLegacyFile), "ordinary uninstall never purges preserved legacy files");

        var reserved = ProjectModFiles.FriendlyFilename(@"C:\incoming\Con.VPKMOD", "unused", new string('f', 80));
        var title = ProjectModFiles.FriendlyFilename(null, "../目录/报告?: ", new string('f', 80));
        var veryLong = ProjectModFiles.FriendlyFilename(null, new string('名', 260), new string('f', 200));
        Require(reserved == "_Con.VPKMOD" && !title.Contains('/') && !title.Contains(':') &&
            veryLong.EndsWith(".vpkmod", StringComparison.Ordinal) && 201 + veryLong.Length <= 250,
            "reserved device, separators and path-length limits are handled");
        Console.WriteLine("PASS · readable real package names, immutable identity, both legacy layouts, preserved installed state.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Mod file baseline regression: " + message);
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }
}
