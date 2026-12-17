using System.Windows;
namespace WorkshopModManager;
public partial class MainWindow
{
    private readonly Dictionary<(ulong,string),PackageAudit> audits = [];
    private CancellationTokenSource? auditSource;
    private static (ulong,string) AuditKey(ulong id,string key) => (id,key.ToUpperInvariant());
    private PackageAudit? LastAudit(ulong id,ProjectState state,string key)
    {
        if (!audits.TryGetValue(AuditKey(id,key),out var old)) return null;
        state.ModBaselines.TryGetValue(key,out var baseline);
        return old.Expected == baseline && string.Equals(old.File,ModCatalog.Info(state,key)?.File??"",StringComparison.OrdinalIgnoreCase) ? old : null;
    }
    private async void AuditOne(object sender,RoutedEventArgs e)
    {
        if(SelectedMod(sender) is { } row) await RunAudits(CurrentId,[row.Key]);
    }
    private async void AuditAll(object sender,RoutedEventArgs e) => await RunAudits(CurrentId,null);
    private void CancelAudit(object sender,RoutedEventArgs e)
    {
        CancelAuditButton.IsEnabled=false;
        ActivityText.Text="正在停止包内容核验…";
        auditSource?.Cancel();
    }
    internal async Task RunAudits(ulong id,string[]? wanted)
    {
        if(id==0 || !await WaitForScan() || id!=CurrentId || auditSource!=null) return;
        var result=new List<(string Key,PackageAudit Audit)>();
        using var cancel=new CancellationTokenSource();auditSource=cancel;
        CancelAuditButton.Visibility=Visibility.Visible;CancelAuditButton.IsEnabled=true;
        var canceled=false;
        try
        {
            if (!await Execute(() => {
                var state=installer.Read(id);
                var imported=state.Imported.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var keys=(wanted ?? state.Imported.ToArray()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                try
                {
                    for(int i=0;i<keys.Length;i++)
                    {
                        var last=System.Diagnostics.Stopwatch.StartNew();
                        string phase=$"核验包 {i+1}/{keys.Length}（上限 8 MiB/s）";
                        installer.Progress?.Invoke(new(phase));
                        var a=installer.AuditPackage(id,state,keys[i],cancel.Token,(bytes,total) => {
                            if(last.ElapsedMilliseconds < 250 && bytes<total) return;
                            last.Restart();installer.Progress?.Invoke(new(phase,bytes,total));
                        },imported);
                        result.Add((keys[i],a));
                    }
                }
                catch(OperationCanceledException) when(cancel.IsCancellationRequested){canceled=true;}
            })) return;
            foreach(var (key,a) in result) audits[AuditKey(id,key)]=a;
            Report(canceled
                ? $"已取消核验；保留已完成的 {result.Count} 项，未修改基线。"
                : $"已核验 {result.Count} 项；内容一致 {result.Count(x=>x.Audit.State==PackageIntegrity.Match)} 项。未修改基线。");
            Render();
        }
        finally
        {
            auditSource=null;
            CancelAuditButton.Visibility=Visibility.Collapsed;
        }
    }
}
