using System.Globalization;
using WorkshopModManager;

internal static class WorkshopRepairChecks
{
    public static void Run(string root)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "repair", "123")).FullName;
        var data = Path.Combine(root, "repair-state");
        var project = new WorkshopItem(123, root, dir, "456");
        var path = Path.Combine(dir, "123_dir.vpk");
        var neighbor = Path.Combine(dir, "publish_data.txt");
        File.WriteAllText(path, "external-mod");
        File.WriteAllText(neighbor, "metadata");
        var log = Path.Combine(root, "steam-workshop-log.txt");
        var started = new DateTime(2026, 1, 1, 10, 0, 0);
        var stamp = started.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        File.WriteAllText(log, $"[{stamp}] [AppID 730] Download item 123 result : OK\n");
        var record = WorkshopRepair.Prepare(data, project, started, new FileInfo(log).Length,game:new Cs2WriteGuard(()=>false));
        Require(!File.Exists(path) && File.Exists(neighbor) && WorkshopRepair.IsPending(data, project.Id));
        var backup = Path.Combine(Path.GetDirectoryName(dir)!, record.BackupName, Path.GetFileName(path));
        Require(File.ReadAllText(backup) == "external-mod");

        record = record with { Requested = true };
        File.AppendAllText(log, $"[{stamp}] [AppID 730] Download item 999 requested by app\n" +
            $"[{stamp}] [AppID 730] Download item 123 result : OK\n");
        Require(WorkshopRepair.DownloadResult(log, 123, record) == null);
        File.AppendAllText(log, $"[{stamp}] [AppID 730] Download item 123 requested by app\n" +
            $"[{stamp}] [AppID 730] Download item 123 result : Locking Failed\n");
        Require(WorkshopRepair.DownloadResult(log, 123, record) == "Locking Failed");
        File.AppendAllText(log, $"[{stamp}] [AppID 730] Download item 123 result : OK\n");
        Require(WorkshopRepair.DownloadResult(log, 123, record) == "OK");

        File.WriteAllText(path, "downloaded-vpk");
        WorkshopRepair.RestoreFiles(data, project.Id, record,new Cs2WriteGuard(()=>false));
        Require(File.ReadAllText(path) == "external-mod" && File.ReadAllText(neighbor) == "metadata");
        Require(!File.Exists(backup) && !WorkshopRepair.IsPending(data, project.Id));

        var selection = ModCatalog.ChangeSelection(["hidden", "first"], ["first", "second"], invert: true);
        Require(selection.All.SequenceEqual(["hidden", "second"]) && selection.Visible.SequenceEqual(["second"]));
        Console.WriteLine("PASS · single-item Steam log, staged VPK recovery and visible-list inversion.");
    }

    private static void Require(bool condition)
    {
        if (!condition)
            throw new InvalidOperationException("Workshop repair regression test failed.");
    }
}
