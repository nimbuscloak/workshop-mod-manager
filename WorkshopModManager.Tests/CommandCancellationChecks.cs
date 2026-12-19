using System.Diagnostics;
using System.Globalization;
using WorkshopModManager;

internal static class CommandCancellationChecks
{
    private static void Require(bool valid) { if(!valid)throw new Exception("Cancellation contract failed."); }
    private sealed class Quiet : IProgress<string> { public void Report(string value) {} }
    private static void Canceled(Action action)
    {
        try { action(); }
        catch(OperationCanceledException){return;}
        throw new Exception("Expected cooperative cancellation.");
    }
    private static void Rename(string path) { File.Move(path,path+".rename");File.Move(path+".rename",path); }

    internal static async Task Run(string root,Func<WorkshopItem,string> createOriginal)
    {
        const ulong id=987;
        var dir=Directory.CreateDirectory(Path.Combine(root,"cancel")).FullName;
        var steamRoot=Directory.CreateDirectory(Path.Combine(dir,"steam")).FullName;
        var workshop=Directory.CreateDirectory(Path.Combine(steamRoot,"steamapps","workshop")).FullName;
        Directory.CreateDirectory(Path.Combine(workshop,"content","730","987"));
        File.WriteAllText(Path.Combine(workshop,"appworkshop_730.acf"), "\"AppWorkshop\" { \"WorkshopItemsInstalled\" { \"987\" { \"manifest\" \"456\" } } }");
        var lib=new SteamLibrary(steamRoot);
        var item=lib.Resolve(id);
        var records=Directory.CreateDirectory(Path.Combine(dir,"record")).FullName;
        var game=new Cs2WriteGuard(()=>false);
        var log=Path.Combine(dir,"fake-steam.log");
        File.WriteAllText(log,"");
        var original=createOriginal(item);
        var part=Path.Combine(item.Directory,Vpk.PartName("987",0));
        var rawOriginal=File.ReadAllBytes(original);
        void Reply(string state)
        {
            var stamp=DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
            File.AppendAllText(log,$"[{stamp}] [AppID 730] Download item 987 requested by app\n[{stamp}] [AppID 730] Download item 987 result : {state}\n");
        }
        WorkshopRepairRecord Current()=>WorkshopRepair.Read(records,id)??throw new Exception("No durable state");
        using(var stop=new CancellationTokenSource())
        {
            Canceled(()=>WorkshopRepair.Prepare(records,item,DateTime.Now,0,stop.Token,game,steps=>stop.Cancel()));
        }
        var split=Current();
        Require(!split.Requested && split.Files.Length==2 && Directory.GetFiles(WorkshopRepair.PreservedDirectory(split),"*.vpk").Length==1);
        foreach(var p in Directory.GetFiles(item.Directory,"*.vpk").Concat(Directory.GetFiles(WorkshopRepair.PreservedDirectory(split),"*.vpk"))) Rename(p);
        var same=WorkshopRepair.Prepare(records,item,DateTime.Now,0,game:game);
        Require(same.BackupName==split.BackupName);
        WorkshopRepair.VerifyStaged(same);
        await WorkshopRepair.WaitForAttempt(records,item,same,log,new Quiet(),default,SteamAttemptMode.Continue,()=>Reply("OK"),()=>false,game);
        File.WriteAllText(original,"foreign Steam output");
        using(var stop=new CancellationTokenSource())
            Canceled(()=>WorkshopRepair.RestoreFiles(records,id,Current(),game,stop.Token,moved:steps=>stop.Cancel()));
        Require(Current().Restoring);
        foreach(var p in Directory.GetFiles(item.Directory,"*.vpk").Concat(Directory.GetFiles(WorkshopRepair.PreservedDirectory(same),"*.vpk"))) Rename(p);
        WorkshopRepair.RestoreFiles(records,id,Current(),game);
        Require(rawOriginal.SequenceEqual(File.ReadAllBytes(original)) && !WorkshopRepair.IsPending(records,id));
        Console.WriteLine("PASS stop after a staging rename and after a restoring rename: immediate release and durable safe continuation.");

        var interrupted=WorkshopRepair.Prepare(records,item,DateTime.Now,0,game:game);
        await WorkshopRepair.WaitForAttempt(records,item,interrupted,log,new Quiet(),default,SteamAttemptMode.Continue,()=>Reply("OK"),()=>false,game);
        var oldJournal=WorkshopRepair.Journal(records,id);
        var oldJournalBytes=File.ReadAllBytes(oldJournal);
        var oldBackup=WorkshopRepair.PreservedDirectory(interrupted);
        // A deliberately poisoned previous original + exclusive journal handle cannot
        // block clean restart; neither source may be read or replayed into the new slot.
        File.WriteAllText(Path.Combine(oldBackup,Path.GetFileName(original)),"OLD_POISON_NEVER_USE");
        var poisonBytes=File.ReadAllBytes(Path.Combine(oldBackup,Path.GetFileName(original)));
        string kept;
        using(var locked=new FileStream(oldJournal,FileMode.Open,FileAccess.Read,FileShare.None))
            kept=WorkshopRepair.PreserveAndRestart(records,id,lib,game,default);
        Require(kept==oldJournal && File.ReadAllBytes(kept).SequenceEqual(oldJournalBytes));
        var fresh=Current();
        Require(fresh.FreshStart && !fresh.Requested && fresh.BackupName!=interrupted.BackupName && WorkshopRepair.Journal(records,id)!=kept);
        WorkshopRepair.Prepare(records,item,DateTime.Now,0,game:game);
        using(var stop=new CancellationTokenSource())
        {
            try
            {
                await WorkshopRepair.WaitForAttempt(records,item,Current(),log,new Quiet(),stop.Token,SteamAttemptMode.Refetch,
                    ()=>stop.Cancel(),()=>false,game);
                throw new Exception("Stale Steam OK accepted.");
            }
            catch(OperationCanceledException){}
        }
        var beforeRestart=WorkshopRepair.Journal(records,id);
        WorkshopRepair.PreserveAndRestart(records,id,lib,game,default);
        Require(WorkshopRepair.Journal(records,id)!=beforeRestart && !Current().Requested);
        WorkshopRepair.Prepare(records,item,DateTime.Now,0,game:game);
        await WorkshopRepair.WaitForAttempt(records,item,Current(),log,new Quiet(),default,SteamAttemptMode.Refetch,
            ()=>{createOriginal(item);using var f=File.Open(original,FileMode.Append);f.WriteByte(117);Reply("OK");},()=>false,game);
        var freshIndex=File.ReadAllBytes(original);
        Require(!rawOriginal.SequenceEqual(freshIndex));
        var report=(Action<string>)(_=>{});
        var manager=new Installer(records,lib.Resolve,s=>report(s),()=>false);
        using(var stop=new CancellationTokenSource())
        {
            manager.Progress=p=>{if(p.Completed>0)stop.Cancel();};
            Canceled(()=>manager.EstablishAfterSteamRepair(item,stop.Token));
        }
        Rename(original);
        Require(manager.Read(id).Baseline==null && WorkshopRepair.IsPending(records,id));
        manager.Progress=null;
        using(var stop=new CancellationTokenSource())
        {
            report=s=>{if(s.StartsWith("正在安全收尾：原子登记",StringComparison.Ordinal))stop.Cancel();};
            manager.EstablishAfterSteamRepair(item,stop.Token);
        }
        var baseline=manager.Read(id).Baseline??throw new Exception("Safe atomic commit did not finish.");
        Require(File.ReadAllBytes(baseline.Snapshot).SequenceEqual(freshIndex) && manager.Read(id).PublishedWorkshopRepair==Current().BackupName);
        Require(File.ReadAllBytes(Path.Combine(oldBackup,Path.GetFileName(original))).SequenceEqual(poisonBytes) && File.Exists(kept));
        manager.EstablishAfterSteamRepair(item);
        Require(!WorkshopRepair.IsPending(records,id));Rename(original);
        Console.WriteLine("PASS clean restart ignores held old journal, poisoned originals and stale OK; stopped retry creates a new slot; canceled snapshot releases VPK; atomic publication then deferred safe finish.");

        // Owned subprocess exercises Windows handle release on process exit, not cancellation of Steam or CS2.
        var helper=Directory.CreateDirectory(Path.Combine(root,"owned-handle-fixture-"+Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(helper,"fixture-marker"),"owned test");
        var dummy=Path.Combine(helper,"dummy.vpk");File.WriteAllText(dummy,"generated data");
        var host=Environment.ProcessPath??throw new InvalidOperationException("No running test executable.");
        var info=new ProcessStartInfo(host){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true};
        if(Path.GetFileNameWithoutExtension(host).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(CommandCancellationChecks).Assembly.Location);
        info.ArgumentList.Add("--hold-fixture-lock");info.ArgumentList.Add(helper);
        using var child=Process.Start(info)??throw new IOException("Could not launch our fixture helper.");
        try
        {
            var watch=Stopwatch.StartNew();
            while(!File.Exists(Path.Combine(helper,"lock-acquired")) && !child.HasExited && watch.Elapsed<TimeSpan.FromSeconds(10))
                await Task.Delay(25);
            Require(!child.HasExited && File.Exists(Path.Combine(helper,"lock-acquired")));
            bool denied=false;
            try { File.Move(dummy,dummy+".rename"); } catch(IOException){denied=true;}
            Require(denied);
            child.Kill(); // exact owned fixture PID only
            Require(child.WaitForExit(5000));
            Rename(dummy);
            using var exclusive=new FileStream(dummy,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
        }
        finally { if(!child.HasExited){child.Kill();child.WaitForExit(5000);} }
        Console.WriteLine("PASS Windows process exit releases the owned subprocess's exclusive VPK handle immediately; rename and exclusive reopen succeed.");

        var crash=Directory.CreateDirectory(Path.Combine(root,"owned-handle-fixture-"+Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(crash,"fixture-marker"),"owned stage test");
        var crashSteam=Directory.CreateDirectory(Path.Combine(crash,"steam")).FullName;
        var crashWorkshop=Directory.CreateDirectory(Path.Combine(crashSteam,"steamapps","workshop")).FullName;
        Directory.CreateDirectory(Path.Combine(crashWorkshop,"content","730","654"));
        File.WriteAllText(Path.Combine(crashWorkshop,"appworkshop_730.acf"),"\"AppWorkshop\" { \"WorkshopItemsInstalled\" { \"654\" { \"manifest\" \"999\" } } }");
        var crashLibrary=new SteamLibrary(crashSteam);var crashItem=crashLibrary.Resolve(654);
        createOriginal(crashItem);
        var crashRecords=Path.Combine(crash,"records");
        var crashLaunch=new ProcessStartInfo(host){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true};
        if(Path.GetFileNameWithoutExtension(host).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
            crashLaunch.ArgumentList.Add(typeof(CommandCancellationChecks).Assembly.Location);
        crashLaunch.ArgumentList.Add("--crash-fixture-stage");crashLaunch.ArgumentList.Add(crash);
        using var writer=Process.Start(crashLaunch)??throw new IOException("Could not launch our stage fixture.");
        try
        {
            var watch=Stopwatch.StartNew();
            while(!File.Exists(Path.Combine(crash,"first-move")) && !writer.HasExited && watch.Elapsed<TimeSpan.FromSeconds(10))
                await Task.Delay(25);
            Require(!writer.HasExited && File.Exists(Path.Combine(crash,"first-move")));
            writer.Kill();Require(writer.WaitForExit(5000)); // exact, owned synthetic fixture only
            var durable=WorkshopRepair.Read(crashRecords,654)??throw new Exception("Missing durable cut.");
            var backup=WorkshopRepair.PreservedDirectory(durable);
            Require(!durable.Requested && Directory.GetFiles(backup,"*.vpk").Length==1 &&
                Directory.GetFiles(crashItem.Directory,"*.vpk").Length==1);
            var fixedState=WorkshopRepair.Prepare(crashRecords,crashItem,DateTime.Now,0,game:game);
            Require(fixedState.BackupName==durable.BackupName && Directory.GetFiles(backup,"*.vpk").Length==2);
            WorkshopRepair.VerifyStaged(fixedState);
            WorkshopRepair.RestoreFiles(crashRecords,654,fixedState,game);
            Require(Directory.GetFiles(crashItem.Directory,"*.vpk").Length==2 && !WorkshopRepair.IsPending(crashRecords,654));
        }
        finally{if(!writer.HasExited){writer.Kill();writer.WaitForExit(5000);}}
        Console.WriteLine("PASS killed owned stage fixture after first original rename; restart reconciles durable journal and restores both originals.");
    }
}
