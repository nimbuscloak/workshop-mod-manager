namespace WorkshopModManager;

internal enum ExternalStatus { Match, Different, Missing, Unreadable, Unverified }
internal sealed record ExternalEvidence(string Kind,string Label,string? File,ExternalStatus Result,string? Expected,string? Actual,string Note)
{
    public string Status => Result switch
    {
        ExternalStatus.Match=>"内容一致",ExternalStatus.Different=>"与登记内容不同",ExternalStatus.Missing=>"文件缺失",
        ExternalStatus.Unreadable=>"被占用或不可读",_=>"未核验"
    };
    public string Details => $"{Kind} · {Label}\n{File ?? "未登记路径"}\n历史 SHA-256：{Expected ?? "无可信历史摘要"}\n实测 SHA-256：{Actual ?? "未计算"}\n{Note}";
}

public sealed partial class Installer
{
    private static bool IsSha(string? value)=>value is {Length:64}&&value.All(Uri.IsHexDigit);

    // The input is a read-only state snapshot. Never run Refresh or Save as part of an external check.
    internal IEnumerable<ExternalEvidence> CheckExternal(ulong id,ProjectState state,WorkshopItem? item,
        IEnumerable<string>? selected,CancellationToken cancel,Action<string>? phase=null)
    {
        if(item==null)
            yield return new("工坊索引","当前目录",null,ExternalStatus.Unverified,null,null,"没有找到唯一的本机工坊项目；仍可独立检查 Mod 文件。");
        else
        {
            cancel.ThrowIfCancellationRequested();
            var basis=state.Baseline;
            var versionMatches=basis is not null && basis.Version==item.Version && SamePath(basis.Target,item.Directory);
            var indexName=versionMatches?basis!.Index:null;
            var validIndexedName=indexName!=null && Path.GetFileName(indexName)==indexName && indexName.EndsWith(".vpk",StringComparison.OrdinalIgnoreCase);
            var file=validIndexedName ? Path.Combine(item.Directory,indexName!) : null;
            ExternalEvidence? fault=null;
            if(file==null)
            {
                try{file=FindIndex(item);}
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {fault=new("工坊索引","当前工坊",null,ExternalStatus.Unverified,null,null,ex.Message);}
            }
            if(fault!=null)yield return fault;
            else if(file!=null)
            {
                var registered=versionMatches&&validIndexedName?
                    state.Installed is { } inst && inst.Version==item.Version ? inst.IndexId : basis!.IndexId
                    : null;
                phase?.Invoke("工坊索引");
                string[]? parts=null;
                var checkedIndex=ProbeExternal("工坊索引",Path.GetFileName(file),file,registered,cancel,
                    versionMatches?"未知摘要只表明外部或未知变化，不能据此归因给特定工具。":"没有当前工坊版本和目录的登记摘要；不会沿用旧基线授权。",()=>{
                        try
                        {
                            parts=new Vpk(file,observation:true).Entries.Values.Where(e=>e.Archive!=Vpk.Inline).Select(e=>e.Carrier)
                                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                        }
                        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException){ }
                    });
                if(checkedIndex.Actual!=null && state.Pending is { } journal &&
                   journal.Version==item.Version && SamePath(journal.Target,item.Directory))
                {
                    if(SamePath(checkedIndex.Actual,journal.Before))
                        checkedIndex=checkedIndex with{Note="与已登记事务提交前的索引一致；本检查不会自动收尾、解除保护或写入。"};
                    else if(SamePath(checkedIndex.Actual,journal.After))
                        checkedIndex=checkedIndex with{Note="与已登记事务提交后的索引一致；本检查不会自动收尾、解除保护或写入。"};
                }
                if(checkedIndex.Result==ExternalStatus.Different && versionMatches && SamePath(checkedIndex.Actual,basis?.IndexId))
                    checkedIndex=checkedIndex with{Note="与已登记的原基线索引一致，但不是当前已安装记录的索引。未改变任何记录。"};
                yield return checkedIndex;
                if(checkedIndex.Actual!=null)
                {
                    if(parts==null)yield return new("引用分卷","无法读取稳定索引",file,ExternalStatus.Unreadable,null,null,"请退出占用程序或等待下载完成后再检查。");
                    else
                    {
                        var known=(versionMatches?basis!.Parts:[]).Concat(versionMatches&&state.Installed?.Version==item.Version?state.Installed.Parts:[])
                            .GroupBy(x=>x.Name,StringComparer.OrdinalIgnoreCase).ToDictionary(x=>x.Key,x=>x.First(),StringComparer.OrdinalIgnoreCase);
                        foreach(var part in parts)
                        {
                            cancel.ThrowIfCancellationRequested();
                            var label=Path.GetFileName(part);
                            var knownStamp=known.GetValueOrDefault(label);
                            if(!SamePath(Path.GetDirectoryName(part),item.Directory))
                            {yield return new("引用分卷",label,part,ExternalStatus.Unreadable,null,null,"索引的分卷不在工坊目录内。");continue;}
                            // 0.10.6 stores lengths/times, not original partition hashes. Never certify these bytes.
                            yield return ProbeStamp(part,knownStamp);
                        }
                    }
                }
            }
        }
        var readHashes=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        var imported=state.Imported.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var revisions=(state.Installed?.Revisions??[]).GroupBy(x=>x.Key,StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x=>x.Key,x=>x.First(),StringComparer.OrdinalIgnoreCase);
        var installed=(state.Installed?.Mods??[]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach(var key in (selected??state.Imported).Where(k=>imported.Contains(k)||installed.Contains(k)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancel.ThrowIfCancellationRequested();
            var mod=ModCatalog.Info(state,key);
            var label=ModCatalog.Label(state,key);
            var known=state.ModBaselines.GetValueOrDefault(key)?.Fingerprint;
            phase?.Invoke(label);
            yield return ProbeProjectExternal("项目副本",label,mod?.File,known,id,cancel,readHashes);
            var origin=mod?.OriginalFile;
            yield return ProbeExternal("外部导入原件",label,origin,known,cancel,
                "比较对象是当前登记的项目版次。不同不代表外部文件就是原版，也不会替换或导入。",readHashes:readHashes);
            if(installed.Contains(key))
            {
                var revision=revisions.GetValueOrDefault(key);
                yield return ProbeProjectExternal("已安装固定版次",label,revision?.Snapshot,revision?.Fingerprint,id,cancel,readHashes);
            }
            else yield return new("已安装固定版次",label,null,ExternalStatus.Unverified,null,null,"此 Mod 没有已安装记录。");
        }
    }

    private ExternalEvidence ProbeProjectExternal(string kind,string label,string? file,string? expected,ulong id,CancellationToken cancel,Dictionary<string,string> readHashes)
    {
        if(file!=null)
        {
            try{modFiles.ValidateReadablePath(id,file);}
            catch(FileNotFoundException){return new(kind,label,file,ExternalStatus.Missing,IsSha(expected)?expected:null,null,"项目文件不存在。");}
            catch(DirectoryNotFoundException){return new(kind,label,file,ExternalStatus.Missing,IsSha(expected)?expected:null,null,"项目文件夹不存在。");}
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {return new(kind,label,file,ExternalStatus.Unreadable,IsSha(expected)?expected:null,null,e.Message);}
        }
        return ProbeExternal(kind,label,file,expected,cancel,"只检查此本机记录，不会更新基线。",readHashes:readHashes);
    }

    private static ExternalEvidence ProbeStamp(string path,FileStamp? stamp)
    {
        try
        {
            CheckLocalPath(path);
            var current=FileStamp.Read(path);
            return new("引用分卷",Path.GetFileName(path),path,ExternalStatus.Unverified,null,null,stamp==null?
                "有引用，无已登记的分卷 SHA-256。":current==stamp?"长度与时间同记录，但没有历史 SHA-256；字节未核验。":
                "长度或时间与记录不同；没有历史 SHA-256，不能判断字节是否一致。");
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            var absent=e is FileNotFoundException or DirectoryNotFoundException;
            return new("引用分卷",Path.GetFileName(path),path,absent?ExternalStatus.Missing:ExternalStatus.Unreadable,null,null,e.Message);
        }
    }

    private static void CheckLocalPath(string path)
    {
        if(!Path.IsPathFullyQualified(path)||path.StartsWith(@"\\")||new DriveInfo(Path.GetPathRoot(path)!).DriveType==DriveType.Network)
            throw new IOException("只处理明确登记的本地文件。");
        var current=Path.GetFullPath(path);
        do
        {
            if(File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))throw new IOException("文件或目录指向其他位置。");
            current=Path.GetDirectoryName(current);
        }while(current!=null);
    }

    private static ExternalEvidence ProbeExternal(string kind,string label,string? file,string? expected,CancellationToken cancel,string note,Action? readReferences=null,Dictionary<string,string>? readHashes=null)
    {
        if(!IsSha(expected))expected=null;
        if(string.IsNullOrWhiteSpace(file))return new(kind,label,file,ExternalStatus.Unverified,expected,null,"没有登记可读取的文件路径。");
        try
        {
            cancel.ThrowIfCancellationRequested();
            CheckLocalPath(file);
            var full=Path.GetFullPath(file);
            if(expected!=null && readHashes!=null && readHashes.TryGetValue(full,out var prior))
                return new(kind,label,file,prior.Equals(expected,StringComparison.OrdinalIgnoreCase)?ExternalStatus.Match:ExternalStatus.Different,
                    expected,prior,note+" 本次与同路径的记录共用一次读取。");
            PackageIoLane.Wait(cancel);
            try
            {
                var before=FileStamp.Read(file);
                using var input=WorkshopObservation.Open(file);
                // No blind reads of huge unregistered VPKMOD files with no meaningful comparison.
                if(expected==null && kind!="工坊索引")
                    return new(kind,label,file,ExternalStatus.Unverified,null,null,note+" 没有历史摘要，未读取包内容。");
                var hashed=HashForAudit(input,cancel,null,AuditBytesPerSecond);
                readReferences?.Invoke();
                if(before!=FileStamp.Read(file)) return new(kind,label,file,ExternalStatus.Unverified,expected,null,"检查期间文件变化；未采信摘要。");
                readHashes?.TryAdd(full,hashed);
                var result=expected==null?ExternalStatus.Unverified:hashed.Equals(expected,StringComparison.OrdinalIgnoreCase)?ExternalStatus.Match:ExternalStatus.Different;
                return new(kind,label,file,result,expected,hashed,note);
            }
            finally { PackageIoLane.Release(); }
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            var absent=e is FileNotFoundException or DirectoryNotFoundException;
            return new(kind,label,file,absent?ExternalStatus.Missing:ExternalStatus.Unreadable,expected,null,e.Message);
        }
    }
}
