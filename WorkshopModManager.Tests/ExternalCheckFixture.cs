using WorkshopModManager;

internal static class ExternalCheckFixture
{
    internal static void Run(string root,Func<WorkshopItem,string> original,
        Func<string,ulong,string,(string Name,byte[] Data)[],string> package)
    {
        var work=Directory.CreateDirectory(Path.Combine(root,"external-check")).FullName;
        var ds=Directory.CreateDirectory(Path.Combine(work,"fixture")).FullName;
        var item=new WorkshopItem(SteamLibrary.Zed,work,ds,"107");
        var db=Path.Combine(work,"tested-state");
        var mgr=new Installer(db,_=>item,_=>{});
        var index=original(item);mgr.Establish(item);
        var external=package(work,item.Id,"fixture.vpkmod",[("external.txt","original"u8.ToArray())]);
        mgr.Import(item,[external]);mgr.Install(item);
        var originalContent=File.ReadAllBytes(external);var change=(byte[])originalContent.Clone();change[^1]^=0x69;
        var stamp=File.GetLastWriteTimeUtc(external);
        File.WriteAllBytes(external,change);File.SetLastWriteTimeUtc(external,stamp);
        var recorded=mgr.Read(item.Id);
        var state=Path.Combine(db,item.Id.ToString(),"state.json");
        var stateBytes=File.ReadAllBytes(state);var gameHash=ModVersions.Identify(index);
        var found=mgr.CheckExternal(item.Id,recorded,item,null,CancellationToken.None).ToArray();
        Must(found,"工坊索引",ExternalStatus.Match);
        Must(found,"引用分卷",ExternalStatus.Unverified);
        Must(found,"项目副本",ExternalStatus.Match);
        Must(found,"外部导入原件",ExternalStatus.Different);
        Must(found,"已安装固定版次",ExternalStatus.Match);
        if(found.Where(e=>e.Kind=="引用分卷").Any(e=>e.Expected!=null||e.Actual!=null))
            throw new Exception("Unsupported historic part hash");
        File.Delete(external);
        Must(mgr.CheckExternal(item.Id,recorded,item,null,CancellationToken.None),"外部导入原件",ExternalStatus.Missing);
        using (var cancellation=new CancellationTokenSource())
        {
            cancellation.Cancel();
            try{mgr.CheckExternal(item.Id,recorded,item,null,cancellation.Token).ToArray();throw new Exception("Expected external check cancel");}
            catch(OperationCanceledException){}
        }
        if(ModVersions.Identify(index)!=gameHash||!File.ReadAllBytes(state).SequenceEqual(stateBytes))
            throw new Exception("External audit wrote to project/game metadata");
        var indexBytes=File.ReadAllBytes(index);var indexTime=File.GetLastWriteTimeUtc(index);
        indexBytes[^1]^=13;File.WriteAllBytes(index,indexBytes);File.SetLastWriteTimeUtc(index,indexTime);
        Must(mgr.CheckExternal(item.Id,recorded,item,[],CancellationToken.None),"工坊索引",ExternalStatus.Different);
        Must(mgr.CheckExternal(item.Id,recorded,item with{Version="changed"},[],CancellationToken.None),"工坊索引",ExternalStatus.Unverified);
        recorded.ModBaselines.Clear();
        Must(mgr.CheckExternal(item.Id,recorded,null,null,CancellationToken.None),"项目副本",ExternalStatus.Unverified);
        Console.WriteLine("PASS · External reads only: original and workshop index detect same-size same-time changes; project and pinned install independent; missing, unknown version, no historic shard hash, cancel, read-only state.");
    }
    private static void Must(IEnumerable<ExternalEvidence> all,string kind,ExternalStatus wanted)
    {
        if(!all.Any(a=>a.Kind==kind&&a.Result==wanted))
            throw new Exception($"External fixture: expected {kind} {wanted}; got "+string.Join(", ",all.Select(a=>$"{a.Kind}={a.Result}")));
    }
}
