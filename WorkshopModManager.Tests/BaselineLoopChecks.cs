using System.Globalization;
using WorkshopModManager;

internal static class BaselineLoopChecks
{
    private static void Require(bool v) { if (!v) throw new Exception("Unexpected baseline test state."); }
    private sealed class Quiet : IProgress<string> { public void Report(string text) {} }
    private static void Throws(Action a,string? message=null)
    {
        try { a(); }
        catch (Exception e) when ((e is IOException or InvalidOperationException or InvalidDataException) &&
             (message==null || e.Message.Contains(message,StringComparison.Ordinal))) { return; }
        throw new Exception("Expected a guarded failure: "+message);
    }
    internal static async Task Run(string root,Func<WorkshopItem,string> createOriginal)
    {
        WorkshopRepairChecks.Run(root); // existing real-format wrong-ID and safe restore fixture
        // Windows sharing semantics, fixture files only. Real-time polling is not used.
        var f=Path.Combine(root,"sharing-probe.dat");var moved=f+".moved";
        File.WriteAllBytes(f,new byte[262144]);
        using(var read=WorkshopObservation.Open(f))
        {
            using(var writer=new FileStream(f,FileMode.Open,FileAccess.Write,FileShare.ReadWrite|FileShare.Delete)) {writer.WriteByte(42);}
            File.Move(f,moved);File.Move(moved,f);
        }
        using(var stop=new CancellationTokenSource())
        {
            try
            {
                using var authoritative=new FileStream(f,FileMode.Open,FileAccess.Read,FileShare.Read);
                Throws(()=>File.Move(f,moved)); // official release share mode: actively denies rename
                Installer.HashForAudit(authoritative,stop.Token,_=>stop.Cancel(),long.MaxValue);
                throw new Exception("expected cooperative cancellation");
            }
            catch(OperationCanceledException){}
        }
        File.Move(f,moved);File.Move(moved,f); // no lingering read handle after cancellation
        var malformed=Path.Combine(root,"broken_dir.vpk");File.WriteAllBytes(malformed,new byte[32]);
        Throws(()=>_ = new Vpk(malformed));File.Move(malformed,malformed+".after-error");
        Console.WriteLine("PASS Windows temp handles: observer permits cooperative update/rename; protected read denies rename while live; cancel and parse-error release handles.");
        const ulong id=123;
        var steamRoot=Directory.CreateDirectory(Path.Combine(root,"steam")).FullName;
        var apps=Directory.CreateDirectory(Path.Combine(steamRoot,"steamapps")).FullName;
        var w=Directory.CreateDirectory(Path.Combine(apps,"workshop")).FullName;
        var dir=Directory.CreateDirectory(Path.Combine(w,"content","730","123")).FullName;
        var manifest=Path.Combine(w,"appworkshop_730.acf");
        void Register(string version,string? path=null)=>File.WriteAllText(path??manifest,
            $"\"AppWorkshop\" {{ \"WorkshopItemsInstalled\" {{ \"123\" {{ \"manifest\" \"{version}\" }} }} }}");
        Register("456");
        var lib=new SteamLibrary(steamRoot);
        var item=lib.Resolve(id);
        var data=Directory.CreateDirectory(Path.Combine(root,"record")).FullName;
        bool? running=false;
        var game=new Cs2WriteGuard(()=>running);
        var manager=new Installer(data,lib.Resolve,_=>{},()=>running);
        manager.Refresh(item);
        var original=createOriginal(item);
        var log=Path.Combine(root,"mock-workshop.log");
        File.WriteAllText(log,"");
        // The game is reported closed, but an ordinary reader still holds the target index.
        // Prepare must not lose the index or a partly staged shard when File.Move is denied.
        using(var held=new FileStream(original,FileMode.Open,FileAccess.Read,FileShare.Read))
            Throws(()=>WorkshopRepair.Prepare(data,item,DateTime.Now,0,game:game));
        Require(File.Exists(original) && File.Exists(Path.Combine(dir,Vpk.PartName("123",0))) && !WorkshopRepair.IsPending(data,id));
        Console.WriteLine("PASS actual Windows read handle on fixture VPK blocks Prepare move; rollback retains originals; release permits retry.");
        running=true;
        Throws(()=>manager.Establish(item),"CS2");
        Throws(()=>manager.ChangeMods(item,["test"]),"CS2");
        Throws(()=>manager.ChangeMods(item,["test"],remove:true),"CS2"); Throws(()=>manager.Restore(item),"CS2");
        Throws(()=>WorkshopRepair.Prepare(data,item,DateTime.Now,0,game:game),"CS2");
        running=null; Throws(()=>manager.Establish(item),"无法确认");
        Require(WorkshopRepair.Read(data,id)==null && File.Exists(original));
        running=false;
        // Stop exactly after the journal is published and before the first move.
        var afterJournal=new Cs2WriteGuard(()=>WorkshopRepair.Read(data,id)!=null);
        Throws(()=>WorkshopRepair.Prepare(data,item,DateTime.Now,0,game:afterJournal),"CS2");
        Require(WorkshopRepair.IsPending(data,id) && File.Exists(original));
        var rec=WorkshopRepair.Prepare(data,item,DateTime.Now,0,game:game);
        // Synthetic interruption after only some of the individually journaled moves.
        File.Move(Path.Combine(WorkshopRepair.PreservedDirectory(rec),Path.GetFileName(original)),original);
        rec=WorkshopRepair.Prepare(data,item,DateTime.Now,0,game:game);
        WorkshopRepair.VerifyStaged(rec);
        Console.WriteLine("PASS game running/unknown blocks create/install/remove/restore; interruption before journal, after journal or mid-stage can retry.");
        var keep=rec.BackupName;
        int n=0;
        WorkshopRepairRecord Read()=>WorkshopRepair.Read(data,id)??throw new Exception("journal missing");
        void Result(string result)
        {
            string stamp=DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
            File.AppendAllText(log,$"[{stamp}] [AppID 730] Download item 123 requested by app\n[{stamp}] [AppID 730] Download item 123 result : {result}\n");
        }
        Task Attempt(SteamAttemptMode mode,Action send,CancellationToken token=default)=>WorkshopRepair.WaitForAttempt(
            data,item,Read(),log,new Quiet(),token,mode,()=>{n++;send();},()=>false,game);
        Throws(()=>Attempt(SteamAttemptMode.Continue,()=>Result("Locking Failed")).GetAwaiter().GetResult(),"Locking Failed");
        Require(n==1 && Read().Requested && !Read().Completed && Read().BackupName==keep);
        Throws(()=>Attempt(SteamAttemptMode.Continue,()=>throw new Exception("unexpected send")).GetAwaiter().GetResult(),"Locking Failed");
        Require(n==1);
        running=true;
        Throws(()=>Attempt(SteamAttemptMode.Continue,()=>throw new Exception("unexpected retry")).GetAwaiter().GetResult(),"Locking Failed");
        Require(n==1);running=false;
        Result("OK");
        Require(WorkshopRepair.DownloadResult(log,id,Read())=="Locking Failed"); // separate subsequent request is not our old attempt
        Console.WriteLine("PASS lock response: recovery state preserved; Continue does not resend.");
        File.Delete(manifest);
        var (prior,present)=lib.ResolveRepair(id,Read());
        Require(!present && prior==item);
        // Exercise the actual UI restoration guard, including a target someone else created.
        File.WriteAllText(original,"unidentified-current-files");
        Throws(()=>manager.RestoreWorkshopBackup(WorkshopRepair.ResolveRestoreTarget(lib,id,Read())),"不能回写");
        Require(File.ReadAllText(original)=="unidentified-current-files" && Read().BackupName==keep);
        WorkshopRepair.VerifyStaged(Read()); File.Delete(original);
        Throws(()=>lib.ResolveRepair(id,Read() with {Target=Path.Combine(root,"arbitrary")}));
        Register("999"); Throws(()=>lib.ResolveRepair(id,Read()),"版本");
        var other=Directory.CreateDirectory(Path.Combine(root,"othersteam")).FullName;
        var otherApps=Directory.CreateDirectory(Path.Combine(other,"steamapps","workshop")).FullName;
        Register("456",Path.Combine(otherApps,"appworkshop_730.acf"));
        var libraries=Path.Combine(apps,"libraryfolders.vdf");
        File.WriteAllText(libraries,"\"libraryfolders\" { \"1\" { \"path\" \""+other.Replace("\\","\\\\")+"\" } }");
        Register("456"); Throws(()=>lib.ResolveRepair(id,Read()),"位置");
        File.Delete(libraries); File.Delete(manifest);
        Console.WriteLine("PASS missing registration is read-only; changed version, other library, arbitrary target rejected.");
        await Attempt(SteamAttemptMode.Refetch,()=>{createOriginal(item); File.Delete(Path.Combine(dir,Vpk.PartName("123",0))); Result("OK");});
        Require(n==2 && Read().BackupName==keep);
        Register("456");
        // Raw Steam OK, but files have not materialized. Continue must not invent a baseline.
        await Attempt(SteamAttemptMode.Continue,()=>throw new Exception("unexpected continue send"));
        Throws(()=>manager.EstablishAfterSteamRepair(lib.Resolve(id)));
        Require(n==2 && manager.Read(id).Baseline==null && WorkshopRepair.IsPending(data,id));
        var before=Read();
        Throws(()=>Attempt(SteamAttemptMode.Refetch,()=>throw new IOException("mock launch error")).GetAwaiter().GetResult(),"mock launch");
        Require(Read().LogOffset==before.LogOffset && Read().Started==before.Started && Read().BackupName==keep);
        // Refetch did not accept the old OK: no new result for this cursor means cancellation, not success.
        using(var ct=new CancellationTokenSource())
        {
            try { await Attempt(SteamAttemptMode.Refetch,()=>ct.Cancel(),ct.Token); throw new Exception("old OK reused"); }
            catch(OperationCanceledException){}
        }
        Require(n==4 && Read().BackupName==keep && WorkshopRepair.IsPending(data,id));
        await Attempt(SteamAttemptMode.Refetch,()=>{File.Delete(original);createOriginal(item); Result("OK");});
        Require(n==5 && lib.ResolveRepair(id,Read()).Installed);
        await Attempt(SteamAttemptMode.Continue,()=>throw new Exception("unexpected send"));
        manager.EstablishAfterSteamRepair(lib.Resolve(id));
        Require(n==5 && !WorkshopRepair.IsPending(data,id) && manager.Read(id).Baseline?.Version=="456");
        var cleanState=File.ReadAllBytes(Path.Combine(data,"123","state.json"));
        var cleanIndex=File.ReadAllBytes(original);
        var standalone=await WorkshopIntegrity.CheckCore(id,log,()=>WorkshopRepair.Read(data,id),
            ()=>Result("OK"),()=>false,()=>manager.ObserveWorkshopStructure(item)+" LOCAL_OK",game,new Quiet(),default);
        Require(standalone.Contains("LOCAL_OK") && !WorkshopRepair.IsPending(data,id));
        Throws(()=>WorkshopIntegrity.CheckCore(id,log,()=>null,()=>Result("Locking Failed"),()=>false,
            ()=>throw new Exception("should not inspect after fail"),game,new Quiet(),default).GetAwaiter().GetResult(),"Locking Failed");
        using(var ct=new CancellationTokenSource())
        {
            try { await WorkshopIntegrity.CheckCore(id,log,()=>null,()=>ct.Cancel(),()=>false,
                ()=>throw new Exception("stale OK incorrectly accepted"),game,new Quiet(),ct.Token); throw new Exception("cancel ignored"); }
            catch(OperationCanceledException){}
        }
        Require(cleanState.SequenceEqual(File.ReadAllBytes(Path.Combine(data,"123","state.json"))) && cleanIndex.SequenceEqual(File.ReadAllBytes(original)));
        Console.WriteLine("PASS independent Steam OK/failure/cancel use fresh cursor; live index and baseline remain identical.");
        // A different registered version never receives the old files. Start an explicit new
        // transaction while retaining both exact journal bytes and the original backup.
        var retired=WorkshopRepair.Prepare(data,item,DateTime.Now,0,game:game);
        var journalPath=Path.Combine(data,"123","workshop-repair.json");
        var journalBytes=File.ReadAllBytes(journalPath);
        var retiredBackup=WorkshopRepair.PreservedDirectory(retired);
        Register("777");
        Throws(()=>WorkshopRepair.ResolveRestoreTarget(lib,id,retired),"版本");
        var archived=WorkshopRepair.PreserveAndRestart(data,id,lib,game,default);
        var fresh=Read();
        Require(fresh.BeganEmpty && fresh.BackupName!=retired.BackupName && fresh.Version=="777" &&
            File.ReadAllBytes(archived).SequenceEqual(journalBytes) && Directory.GetFiles(retiredBackup,"*.vpk").Length==2);
        var newItem=lib.Resolve(id);
        WorkshopRepair.Prepare(data,newItem,DateTime.Now,0,game:game);
        await WorkshopRepair.WaitForAttempt(data,newItem,Read(),log,new Quiet(),default,SteamAttemptMode.Refetch,
            ()=>{createOriginal(newItem);Result("OK");},()=>false,game);
        manager.EstablishAfterSteamRepair(newItem);
        Require(manager.Read(id).Baseline?.Version=="777" && !WorkshopRepair.IsPending(data,id) &&
            File.Exists(archived) && Directory.GetFiles(retiredBackup,"*.vpk").Length==2);
        Console.WriteLine("PASS explicit restart on a new registered version; old journal and staged files preserved after commit.");
        Console.WriteLine("PASS cached OK+missing VPK blocks publication; explicit refetch/cancel/launch failure preserve backup; fresh OK+files commits once.");
    }
}
