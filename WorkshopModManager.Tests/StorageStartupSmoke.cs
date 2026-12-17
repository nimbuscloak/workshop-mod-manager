using WorkshopModManager;

internal static class StorageStartupSmoke
{
    internal static void Run(string root)
    {
        var fixture = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(root), Guid.NewGuid().ToString("N"))).FullName;
        var old = CreateData("original");
        var saved = CreateData("previous-use");
        var expectedOld = File.ReadAllBytes(Path.Combine(old, "settings.json"));
        var expectedSaved = File.ReadAllBytes(Path.Combine(saved, "settings.json"));
        WorkshopItem NoSteam(ulong id) => throw new InvalidOperationException($"Unexpected real Steam lookup: {id}");
        var active = old;

        DataTransfer.Run(old, saved, DataTransferMode.SwitchOnly, AppContext.BaseDirectory,
            path => active = path, CancellationToken.None);
        var reopened = new Installer(active, NoSteam, _ => {});
        Require(DataLocation.Same(active, saved) && reopened.Read(918001).Selected.Count == 0,
            "switch to a valid previously used local root");

        var back = DataTransfer.CheckStartupReturn(active, old, AppContext.BaseDirectory);
        var prior = new Installer(back.Previous, NoSteam, _ => {});
        Require(DataLocation.Same(back.Current, saved) && DataLocation.Same(back.Previous, old) &&
            prior.Read(918001).Selected.Count == 0, "safe return preparation for two healthy inactive workspaces");

        var empty = Path.Combine(fixture, "empty destination");
        DataTransfer.Run(active, empty, DataTransferMode.SwitchOnly, AppContext.BaseDirectory,
            path => active = path, CancellationToken.None);
        var fresh = new Installer(active, NoSteam, _ => {});
        Require(DataLocation.Same(active, empty) && fresh.Locations == StorageSettings.Load(empty) &&
            !Directory.EnumerateFileSystemEntries(empty).Any(),
            "fresh root uses defaults after the temporary write check disappears");
        Require(File.ReadAllBytes(Path.Combine(old, "settings.json")).SequenceEqual(expectedOld) &&
            File.ReadAllBytes(Path.Combine(saved, "settings.json")).SequenceEqual(expectedSaved),
            "healthy existing settings preserved byte-for-byte");
        Console.WriteLine("PASS · valid existing root, guarded return preparation, valid empty root, settings retained; no registry, real Steam, install or uninstall used.");

        string CreateData(string name)
        {
            var folder = Directory.CreateDirectory(Path.Combine(fixture, name)).FullName;
            new StorageSettings(Path.Combine(folder, "baselines"), Path.Combine(folder, "cache")).Save(folder);
            var installer = new Installer(folder, _ => throw new InvalidOperationException("Unexpected Steam access"), _ => {});
            installer.Save(918001, new ProjectState());
            UpgradeRecords.Prepare(folder, UpgradeRecords.CurrentVersion);
            return folder;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Normal-path regression: " + message);
    }
}

