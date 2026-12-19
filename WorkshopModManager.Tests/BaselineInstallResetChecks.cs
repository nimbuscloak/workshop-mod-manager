using System.Globalization;
using System.Security.Cryptography;
using WorkshopModManager;

internal static class BaselineInstallResetChecks
{
    private static void Require(bool valid) { if(!valid)throw new Exception("Clean baseline install-state contract failed."); }
    private static void Rejected(Action operation)
    {
        try { operation(); }
        catch(Exception e) when(e is InvalidOperationException or InvalidDataException or IOException){return;}
        throw new Exception("An overlay was incorrectly accepted as a clean baseline.");
    }
    private sealed class Quiet : IProgress<string> { public void Report(string text) {} }

    internal static async Task Run(string root,Func<WorkshopItem,string> createOriginal)
    {
        var fixture=Directory.CreateDirectory(Path.Combine(root,"baseline-status")).FullName;
        var steamRoot=Directory.CreateDirectory(Path.Combine(fixture,"steam")).FullName;
        var workshop=Directory.CreateDirectory(Path.Combine(steamRoot,"steamapps","workshop")).FullName;
        var records=Path.Combine(fixture,"state");
        var appWorkshop=Path.Combine(workshop,"appworkshop_730.acf");
        const ulong a=401,b=402,c=403;
        var keys=new[]{"one","two","draft-only"};
        void Register(string version)=>File.WriteAllText(appWorkshop,
            $"\"AppWorkshop\" {{ \"WorkshopItemsInstalled\" {{ \"401\" {{ \"manifest\" \"{version}\" }} \"402\" {{ \"manifest\" \"107\" }} \"403\" {{ \"manifest\" \"107\" }} }} }}");
        Register("107");
        foreach(var id in new[]{a,b,c})Directory.CreateDirectory(Path.Combine(workshop,"content","730",id.ToString(CultureInfo.InvariantCulture)));
        var steam=new SteamLibrary(steamRoot);
        var installer=new Installer(records,steam.Resolve,_=>{},()=>false);
        var game=installer.Game;
        var first=steam.Resolve(a);var other=steam.Resolve(b);var direct=steam.Resolve(c);
        foreach(var item in new[]{first,other,direct}){createOriginal(item);installer.Establish(item);}
        string State(ulong id)=>Path.Combine(records,id.ToString(CultureInfo.InvariantCulture),"state.json");
        string Index(WorkshopItem item)=>Path.Combine(item.Directory,item.Id+"_dir.vpk");
        string Digest(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
        var aIndex=Index(first);
        var original=File.ReadAllBytes(aIndex);
        var changed=original.Concat(new byte[]{99}).ToArray();
        var installed=new Installation("107",Digest(changed),[],["one","two"]);
        void Seed(ulong id,bool active)
        {
            var state=installer.Read(id);
            state.AutoInstall=true; // historical preference may persist but cannot queue or apply mods.
            state.Imported.AddRange(keys);
            state.Selected.AddRange(keys);
            state.Installed=active ? installed : null;
            state.PreviousInstallation=installed;
            state.LastAppliedMods=["one","two"];
            state.ModTags["one"]=["keep"];
            state.TagWarnings["keep"]=true;
            installer.Save(id,state);
        }
        Seed(a,true);Seed(b,true);Seed(c,false);
        var unrelated=File.ReadAllBytes(State(b));
        var priorState=File.ReadAllBytes(State(a));
        File.WriteAllBytes(aIndex,changed);
        var inspected=installer.InspectBaseline(first);
        Require(inspected.ContainsManagedOutput);
        Rejected(()=>installer.EstablishExternallyVerified(first,inspected));
        Require(File.ReadAllBytes(State(a)).SequenceEqual(priorState));

        File.WriteAllBytes(aIndex,original);
        Register("108");var updated=steam.Resolve(a);
        var reviewed=installer.InspectBaseline(updated);
        Require(!reviewed.ContainsManagedOutput && File.ReadAllBytes(State(a)).SequenceEqual(priorState));
        _=installer.ObserveWorkshopStructure(updated);
        Require(File.ReadAllBytes(State(a)).SequenceEqual(priorState));
        using(var stop=new CancellationTokenSource())
        {
            installer.Progress=p=>{if(p.Completed>0)stop.Cancel();};
            try { installer.EstablishExternallyVerified(updated,reviewed,stop.Token);throw new Exception("Cancellation was lost."); }
            catch(OperationCanceledException){}
        }
        installer.Progress=null;
        Require(File.ReadAllBytes(State(a)).SequenceEqual(priorState));
        installer.EstablishExternallyVerified(updated,reviewed);
        var reopened=new Installer(records,steam.Resolve,_=>{},()=>false);
        void RequireReset(ProjectState state)
        {
            Require(state.Installed==null && state.PreviousInstallation==null && state.Pending==null);
            Require(state.Selected.Count==0 && state.LastAppliedMods is {Length:0} && state.AutoInstall);
            Require(state.Imported.SequenceEqual(keys) && state.ModTags["one"].SequenceEqual(["keep"]) && state.TagWarnings["keep"]);
        }
        RequireReset(reopened.Read(a));
        RequireReset(reopened.Refresh(updated));
        Require(reopened.Read(a).Baseline?.Version=="108" && File.ReadAllBytes(aIndex).SequenceEqual(original));
        Require(File.ReadAllBytes(State(b)).SequenceEqual(unrelated) && reopened.Read(b).Installed?.Mods.Length==2);
        installer.Establish(direct,replaceExisting:true);
        RequireReset(reopened.Read(c));
        Console.WriteLine("PASS rejected live overlay, verify-only and canceled snapshot leave installed/queue state unchanged; local clean refresh resets all mods with legacy auto-install true; other project and catalogue preserved.");

        // A known in-flight install result must never seed even an explicit fresh Steam baseline.
        var stagedDir=Directory.CreateDirectory(Path.Combine(updated.Directory,".workshop-mod-"+Guid.NewGuid().ToString("N"))).FullName;
        var pendingState=reopened.Read(a);
        pendingState.Installed=installed;
        pendingState.Selected.AddRange(keys);
        pendingState.PreviousInstallation=installed;
        pendingState.LastAppliedMods=["one","two"];
        // Use a distinct result omitted from the active Installed record, to exercise Pending.Result identity.
        var interruptedBytes=original.Concat(new byte[]{77}).ToArray();
        pendingState.Pending=new(updated.Version,updated.Directory,stagedDir,Path.GetFileName(aIndex),
            Digest(original),Digest(interruptedBytes),[],[],new Installation(updated.Version,Digest(interruptedBytes),[],["two"]));
        pendingState.Staging.Add(new(updated.Directory,stagedDir));
        reopened.Save(a,pendingState);
        var durablePending=File.ReadAllBytes(State(a));
        var log=Path.Combine(fixture,"mock-steam.log");File.WriteAllText(log,"");
        void Reply()
        {
            var t=DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
            File.AppendAllText(log,$"[{t}] [AppID 730] Download item 401 requested by app\n[{t}] [AppID 730] Download item 401 result : OK\n");
        }
        async Task StartNew(byte[] expected)
        {
            WorkshopRepair.PreserveAndRestart(records,a,steam,game,default);
            var repair=WorkshopRepair.Prepare(records,updated,DateTime.Now,0,game:game);
            await WorkshopRepair.WaitForAttempt(records,updated,repair,log,new Quiet(),default,SteamAttemptMode.Refetch,
                ()=>{createOriginal(updated);File.WriteAllBytes(aIndex,expected);Reply();},()=>false,game);
        }
        await StartNew(interruptedBytes);
        Rejected(()=>reopened.EstablishAfterSteamRepair(updated));
        Require(File.ReadAllBytes(State(a)).SequenceEqual(durablePending));
        await StartNew(original);
        reopened.EstablishAfterSteamRepair(updated);
        var end=reopened.Read(a);
        RequireReset(end);
        Require(end.ArchivedTransactions.Count==1 && end.ArchivedTransactions[0].Stage==stagedDir &&
            Directory.Exists(stagedDir) && end.KnownManagedOutputs.Any(x=>x.IndexId==Digest(interruptedBytes)));
        Require(!WorkshopRepair.IsPending(records,a) && File.ReadAllBytes(State(b)).SequenceEqual(unrelated));
        Console.WriteLine("PASS fresh Steam commit rejects pending overlay; only verified clean publication resets pending queue and archives recovery evidence without touching another project.");
    }
}
