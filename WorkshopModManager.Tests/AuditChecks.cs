using WorkshopModManager;
internal static class AuditChecks
{
    internal static void Run(string root,Func<WorkshopItem,string> orig,Func<string,ulong,string,(string Name,byte[] Data)[],string> mod)
    {
        var dir=Directory.CreateDirectory(Path.Combine(root,"audit")).FullName; var item=new WorkshopItem(SteamLibrary.Zed,dir,dir,"audit");
        var mgr=new Installer(Path.Combine(dir,"data"),_=>item,_=>{}); orig(item); mgr.Establish(item);
        var key=mod(dir,item.Id,"audit.vpkmod",[("audit.txt",[1,2,3])]);mgr.Import(item,[key]); var state=mgr.Read(item.Id);
        var rec=Path.Combine(mgr.Storage,item.Id.ToString(),"state.json");var before=File.ReadAllBytes(rec);var file=ModCatalog.Source(state,key);
        PackageAudit Ch(PackageIntegrity expected){var a=mgr.AuditPackage(item.Id,state,key);if(a.State!=expected)throw new Exception($"Audit {expected}: {a}");return a;}
        var baseline=state.ModBaselines[key];var time=File.GetLastWriteTimeUtc(file);
        if(Ch(PackageIntegrity.Match).Actual!=ModVersions.Identify(key))throw new Exception("Hash mismatch");
        var bytes=File.ReadAllBytes(file);bytes[^1]^=0x78;File.WriteAllBytes(file,bytes);File.SetLastWriteTimeUtc(file,time);
        if(Ch(PackageIntegrity.Mismatch).Actual==baseline.Fingerprint)throw new Exception("Same-size same-time tamper ignored");
        state.ModBaselines.Remove(key);if(Ch(PackageIntegrity.NoBaseline).Actual!=ModVersions.Identify(file))throw new Exception("Directory trusted");
        state.ModBaselines[key]=baseline;using(var locked=File.Open(file,FileMode.Open,FileAccess.Read,FileShare.None)){Ch(PackageIntegrity.Unreadable);}
        var part=state.PackageInfo[key];state.PackageInfo[key]=part with{File=key};Ch(PackageIntegrity.Unreadable);state.PackageInfo[key]=part;
        File.Delete(file);Ch(PackageIntegrity.Missing);
        if(!File.ReadAllBytes(rec).SequenceEqual(before)||mgr.Read(item.Id).ModBaselines[key]!=baseline)throw new Exception("Audit mutated project");
        var block=new byte[1024*1024];new Random(104).NextBytes(block);
        using(var stream=new MemoryStream(block))
        {
            var stopwatch=System.Diagnostics.Stopwatch.StartNew();
            var digest=Installer.HashForAudit(stream,CancellationToken.None,null,4*1024*1024);
            if(stopwatch.ElapsedMilliseconds<225 || digest!=ModVersions.Identify(new MemoryStream(block)))
                throw new Exception("Rate limit or byte digest failed");
        }
        using(var stop=new CancellationTokenSource())
        using(var stream=new MemoryStream(block))
        {
            stop.CancelAfter(60);
            try{Installer.HashForAudit(stream,stop.Token,null,64*1024);throw new Exception("Canceled hash returned a verdict");}
            catch(OperationCanceledException) when(stop.IsCancellationRequested){}
            if(stream.Position>=stream.Length)throw new Exception("Cancellation read entire file");
        }
        Console.WriteLine("PASS SHA-256: real bytes, same-size same-time corruption, no independent baseline, locked/external/missing, no state mutation.");
    }
}