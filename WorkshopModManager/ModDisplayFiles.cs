using System.Windows;
namespace WorkshopModManager;

// Display metadata is never authorization for opening, installing, deleting, or restoring a package.
internal sealed class ModDisplayFiles(Func<string, FileStamp?>? read = null)
{
    private readonly Dictionary<string, FileStamp?> seen=new(StringComparer.OrdinalIgnoreCase);
    public int Probes {get;private set;}
    public FileStamp? Get(string? file)
    {
        if(string.IsNullOrWhiteSpace(file))return null;
        if(seen.TryGetValue(file,out var previous))return previous;
        Probes++;
        var result=(read??ReadDisk)(file);
        seen.Add(file,result);
        return result;
    }

    private static FileStamp? ReadDisk(string path)
    {
        try
        {
            var info=new FileInfo(path);
            if(!info.Exists)return null;
            return new(info.Name,info.Length,info.LastWriteTimeUtc);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException){return null;}
    }
}

public partial class MainWindow
{
    private ModDisplayFiles displayFiles=new();
    internal int DisplayMetadataProbes=>displayFiles.Probes;

    private async void RefreshFileDisplay(object sender,RoutedEventArgs e)
    {
        var id=CurrentId;
        if(id==0||!await WaitForScan()||id!=CurrentId)return;
        var observations=new ModDisplayFiles();
        if(!await Execute(()=>{
            var state=installer.Read(id);
            observations.Get(state.Baseline?.Snapshot);
            foreach(var key in state.Imported)observations.Get(installer.FindProjectModFile(id,state,key));
            foreach(var revision in state.ModRevisions.Concat(state.Installed?.Revisions??[]))observations.Get(revision.Snapshot);
        })||id!=CurrentId)return;
        displayFiles=observations;
        Render();
        ActivityText.Text="已刷新文件状态。显示缓存不作为装卸依据。";
    }
}
