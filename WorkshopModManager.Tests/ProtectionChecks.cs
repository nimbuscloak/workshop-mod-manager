using System.IO.Hashing;
using System.Text;
using WorkshopModManager;
internal static class ProtectionChecks
{
    internal static void Run(string root)
    {
        var work=Directory.CreateDirectory(Path.Combine(root,"protection-checks")).FullName;
        var folder=Directory.CreateDirectory(Path.Combine(work,"game")).FullName;
        var item=new WorkshopItem(1590,work,folder,"v1");var storage=Path.Combine(work,"storage");
        var file=Path.Combine(folder,"1590_dir.vpk");var second=Path.Combine(folder,"1590_001.vpk");
        File.WriteAllText(file,"original-a");File.WriteAllText(second,"original-b");
        var repair=WorkshopRepair.Prepare(storage,item,DateTime.Now,0);
        var backup=Path.Combine(work,repair.BackupName);
        var staged=Path.Combine(backup,Path.GetFileName(file));var staged2=Path.Combine(backup,Path.GetFileName(second));
        File.WriteAllText(file,"download__a");File.WriteAllText(second,"download__b");
        // Reproduced on 0.10.5: a missing original plus unrelated same-name file falsely cleared the journal.
        File.Delete(staged2);
        Reject(()=>WorkshopRepair.RestoreFiles(storage,item.Id,repair with {Requested=true}),"missing backup");
        Reject(()=>WorkshopRepair.Prepare(storage,item,DateTime.Now,0),"repair cannot override damaged log");
        Check(File.Exists(staged)&&File.ReadAllText(file)=="download__a"&&WorkshopRepair.IsPending(storage,item.Id),"preflight moved files or cleared journal");
        File.WriteAllText(staged2,"original-x");
        Reject(()=>WorkshopRepair.RestoreFiles(storage,item.Id,repair),"same-length different hash");
        Check(File.Exists(staged)&&File.ReadAllText(second)=="download__b","corrupt backup changed files");
        File.WriteAllText(staged2,"original-b");
        File.SetAttributes(second,FileAttributes.ReadOnly);
        try{Reject(()=>WorkshopRepair.RestoreFiles(storage,item.Id,repair),"readonly target");}
        finally{File.SetAttributes(second,FileAttributes.Normal);}
        using(var use=new FileStream(second,FileMode.Open,FileAccess.Read,FileShare.None))
            Reject(()=>WorkshopRepair.RestoreFiles(storage,item.Id,repair),"in-use target");
        Reject(()=>WorkshopRepair.RestoreFiles(storage,item.Id,repair with{Originals=null}),"legacy no proven bytes");
        // Simulate crash after first file was restored. Resume must accept the exact same old bytes, not the filename.
        Directory.CreateDirectory(Path.Combine(backup,"steam-download"));
        File.Move(file,Path.Combine(backup,"steam-download",Path.GetFileName(file)));File.Move(staged,file);
        WorkshopRepair.RestoreFiles(storage,item.Id,repair);
        Check(File.ReadAllText(file)=="original-a"&&File.ReadAllText(second)=="original-b"&&!WorkshopRepair.IsPending(storage,item.Id),"failed to resume verified restore");
        Check(File.ReadAllText(Path.Combine(backup,"steam-download",Path.GetFileName(second)))=="download__b","external output was discarded");
        File.Delete(second);
        WriteIndex(file,"before");
        var mgr=new Installer(storage,_=>item,_=>{});
        mgr.Establish(item);var state=mgr.Read(item.Id);var previous=state.Baseline!;
        var beforeBytes=File.ReadAllBytes(file);
        var nextRepair=WorkshopRepair.Prepare(storage,item,DateTime.Now,0);
        WriteIndex(file,"verified-new");
        var output=ModVersions.Identify(file);var chosen=Path.Combine(Path.GetDirectoryName(previous.Snapshot)!,"chosen-fixture.vpk");
        File.Copy(file,chosen);
        state.Baseline=previous with{Snapshot=chosen,IndexId=output};
        state.PublishedWorkshopRepair=nextRepair.BackupName;
        mgr.Save(item.Id,state); // crash after atomic project publication, before repair journal completion
        Reject(()=>mgr.RestoreWorkshopBackup(item),"cannot roll old backup back over committed new baseline","已经提交");
        var verified=File.ReadAllBytes(chosen);
        File.WriteAllText(chosen,"damaged snapshot");
        Reject(()=>mgr.Refresh(item),"new snapshot corrupt must retain backup");
        Check(WorkshopRepair.IsPending(storage,item.Id)&&ModVersions.Identify(file)==output,"damaged snapshot was accepted");
        File.WriteAllBytes(chosen,verified);
        mgr.Refresh(item);
        Check(!WorkshopRepair.IsPending(storage,item.Id)&&ModVersions.Identify(file)==output,"published repair did not resume safely");
        // Simulate an interrupted index swap, then a third, externally modified index.
        var stage=Directory.CreateDirectory(Path.Combine(folder,".workshop-mod-ff61b737673a4be9990f982d46374ed0")).FullName;
        state=mgr.Read(item.Id);state.Pending=new(item.Version,folder,stage,Path.GetFileName(file),output,previous.IndexId,[],[],null);
        state.Staging.Add(new(folder,stage));mgr.Save(item.Id,state);
        WriteIndex(file,"external");
        Reject(()=>mgr.Refresh(item),"third index stays protected");
        Check(mgr.Read(item.Id).Pending!=null&&Directory.Exists(stage)&&mgr.ProtectionDetails(item.Id).Contains(output),"unsafe index was accepted or diagnostics lost");
        File.WriteAllBytes(file,verified);mgr.Refresh(item);
        Check(mgr.Read(item.Id).Pending==null,"known-before failed to unlock");
        // A staged copy corrupted just before replacement cannot change the target VPK.
        WriteIndex(file,"installed");var installed=ModVersions.Identify(file);
        state=mgr.Read(item.Id);state.Installed=new(item.Version,installed,[],["fake"]);mgr.Save(item.Id,state);
        mgr.Progress=progress=>{
            if(progress.Phase!="提交工坊索引")return;
            var scratch=mgr.Read(item.Id).Staging.Last().Path;
            File.AppendAllText(Path.Combine(scratch,Path.GetFileName(file)),"changed");
        };
        Reject(()=>mgr.Restore(item),"tampered staged index");
        Check(ModVersions.Identify(file)==installed&&mgr.Read(item.Id).Installed?.IndexId==installed,"bad staged bytes replaced installed index");
        var update=Directory.CreateDirectory(Path.Combine(work,GitHubUpdates.StageName)).FullName;
        File.WriteAllText(Path.Combine(update,"managed-by-workshop-mod-manager"),"");
        var active=Path.Combine(update,"active");File.WriteAllText(active,"");
        var now=DateTime.UtcNow;File.SetLastWriteTimeUtc(active,now.AddMinutes(-3));
        File.WriteAllText(Path.Combine(update,"unchanged.fixture"),"safe");
        Check(UpdateStage.QuarantineIdlePortable(update,now,()=>true)==null,"live updater still protected");
        File.WriteAllText(Path.Combine(update,"applying"),"current");
        Check(UpdateStage.QuarantineIdlePortable(update,now,()=>false)==null,"applying stage still protected");
        File.Delete(Path.Combine(update,"applying"));
        var moved=UpdateStage.QuarantineIdlePortable(update,now,()=>false);
        Check(moved!=null&&!Directory.Exists(update)&&File.ReadAllText(Path.Combine(moved,"unchanged.fixture"))=="safe","orphan did not safely clear");
        using var memory=new MemoryStream();
        using(var zip=new System.IO.Compression.ZipArchive(memory,System.IO.Compression.ZipArchiveMode.Create,true))
        {
            using var entry=zip.CreateEntry("state.json").Open();entry.Write("bad"u8);
        }
        memory.Position=0;
        using var readZip=new System.IO.Compression.ZipArchive(memory,System.IO.Compression.ZipArchiveMode.Read);
        Reject(()=>UpgradeRecords.VerifyRecords(readZip,new Dictionary<string,string>{{"state.json",new string('0',64)}}),"bad upgrade zip");
        Console.WriteLine("PASS · stale portable active marker safely quarantined and bad upgrade backup refused");
        Console.WriteLine("PASS · read-only/locked/damaged/missing restore, verified interrupted resume, publication crash barrier, external pending index and staged hash guard.");
    }
    private static void WriteIndex(string path,string value)
    {
        var bytes=Encoding.UTF8.GetBytes(value);
        var swap=path+".fixture";Vpk.WriteIndex(swap,[new("original.txt",Crc32.HashToUInt32(bytes),Vpk.Inline,0,0,bytes,"",0)],null);
        File.Move(swap,path,true);
    }
    private static void Reject(Action run,string label,string? contains=null)
    {
        try {run();}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        { if(contains==null||ex.Message.Contains(contains))return;throw; }
        throw new Exception("Protection did not block: "+label);
    }
    private static void Check(bool ok,string label){if(!ok)throw new Exception("Protection fixture: "+label);}
}
