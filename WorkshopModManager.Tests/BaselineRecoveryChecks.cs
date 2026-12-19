using System.IO.Hashing;
using WorkshopModManager;

internal static class BaselineRecoveryChecks
{
    internal static void Run(string root)
    {
        var work = Directory.CreateDirectory(Path.Combine(root, "baseline-recovery")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(work, "fixture")).FullName;
        var item = new WorkshopItem(44321, work, folder, "v1");
        var path = Path.Combine(folder, $"{item.Id}_dir.vpk");
        var installer = new Installer(Path.Combine(work, "state"), _ => item, Console.WriteLine,()=>false);
        WriteIndex(path, "clean-a");
        installer.Establish(item);
        var clean = installer.Read(item.Id).Baseline!;
        var cleanBytes = File.ReadAllBytes(path);

        WriteIndex(path, "modded-b");
        var modifiedId = ModVersions.Identify(path);
        var registered = installer.Read(item.Id);
        registered.Installed = new(item.Version, modifiedId, [], ["fixture.vpkmod"]);
        registered.Imported.Add("fixture.vpkmod");
        registered.Selected.Add("fixture.vpkmod");
        installer.Save(item.Id, registered);
        Require(installer.InspectBaseline(item).ContainsManagedOutput, "managed index cannot be accepted");
        ExpectBlocked(() => installer.EstablishExternallyVerified(item, installer.InspectBaseline(item)));
        Require(installer.Read(item.Id).Installed?.IndexId == modifiedId, "decline preserves installed metadata");

        File.WriteAllBytes(path, cleanBytes);
        Require(installer.IsBaselineDrifted(item, installer.Read(item.Id)), "external rollback triggers stale installation status");
        installer.EstablishExternallyVerified(item, installer.InspectBaseline(item));
        var rebased = installer.Read(item.Id);
        Require(rebased.Installed == null && rebased.Selected.Count==0 && rebased.Imported.Contains("fixture.vpkmod") &&
            rebased.Baseline!.Snapshot == clean.Snapshot && File.Exists(clean.Snapshot) &&
            rebased.KnownManagedOutputs.Any(output => output.IndexId == modifiedId), "validated equality recovers same-version base");

        var originalSnapshot = rebased.Baseline!.Snapshot;
        WriteIndex(path, "verified-c");
        var reviewed = installer.InspectBaseline(item);
        WriteIndex(path, "changed-after-review");
        ExpectBlocked(() => installer.EstablishExternallyVerified(item, reviewed));
        Require(installer.Read(item.Id).Baseline!.Snapshot == originalSnapshot, "candidate must match the exact inspected index");
        WriteIndex(path, "verified-c");
        installer.EstablishExternallyVerified(item, installer.InspectBaseline(item));
        var changed = installer.Read(item.Id);
        Require(changed.Baseline!.IndexId != clean.IndexId && changed.ArchivedBaselines.Any(entry => entry.Snapshot == originalSnapshot) &&
            File.Exists(originalSnapshot), "legitimate same-version rebuild preserves old snapshot");
        Require(!installer.IsBaselineDrifted(item, changed), "recovered project becomes ready");

        WriteIndex(path, "modded-b");
        Require(installer.InspectBaseline(item).ContainsManagedOutput, "previously installed index stays recognized");

        var verified = installer.Read(item.Id);
        verified.Installed = new(item.Version, modifiedId, [], ["fixture.vpkmod"]);
        installer.Save(item.Id, verified);
        var pendingRepair = WorkshopRepair.Prepare(installer.Storage, item, DateTime.Now, 0,game:installer.Game);
        WriteIndex(path, "steam-verified-d");
        installer.EstablishAfterSteamRepair(item);
        var steamRebuilt = installer.Read(item.Id);
        Require(steamRebuilt.Installed == null && steamRebuilt.Baseline!.IndexId != modifiedId &&
            !WorkshopRepair.IsPending(installer.Storage, item.Id) && pendingRepair.Files.Length == 1,
            "verified repair can finish while installed metadata is stale");
        Console.WriteLine("PASS · explicit baseline recovery, archived snapshots and stale installation repair.");
    }

    private static void WriteIndex(string path, string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        var scratch = path + ".fixture";
        Vpk.WriteIndex(scratch, [new("fixture.txt", Crc32.HashToUInt32(bytes), Vpk.Inline, 0, 0, bytes, "", 0)], null);
        File.Move(scratch, path, overwrite: true);
    }

    private static void ExpectBlocked(Action action)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Expected a baseline recovery guard to reject this operation.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException($"Baseline recovery fixture: {message}");
    }
}
