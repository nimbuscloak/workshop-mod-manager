using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace WorkshopModManager;

public partial class MainWindow
{
    private async void CheckExternal(object sender,RoutedEventArgs e)
    {
        var id=CurrentId;
        if(id==0||!await WaitForScan()||id!=CurrentId||auditSource!=null)return;
        var selected=Mods.SelectedItems.OfType<ModRow>().Select(r=>r.Key).ToArray();
        var results=new List<ExternalEvidence>();
        using var cancel=new CancellationTokenSource();
        auditSource=cancel;CancelAuditButton.Visibility=Visibility.Visible;CancelAuditButton.IsEnabled=true;
        try
        {
            if(!await Execute(() => {
                var state=installer.Read(id);
                WorkshopItem? item=null;
                try{item=steam.Resolve(id);}
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidOperationException){ }
                try
                {
                    foreach(var evidence in installer.CheckExternal(id,state,item,selected.Length>0?selected:null,cancel.Token,
                        name=>PublishProgress(new($"外部变更检查 · {name}（只读上限 8 MiB/s）"))))
                        results.Add(evidence);
                }
                catch(OperationCanceledException) when(cancel.IsCancellationRequested){ }
            }))return;
            if(id==CurrentId)
                DisplayExternalCheck(results,cancel.IsCancellationRequested,selected.Length);
        }
        finally{auditSource=null;CancelAuditButton.Visibility=Visibility.Collapsed;}
    }

    private void DisplayExternalCheck(List<ExternalEvidence> results,bool canceled,int selected)
    {
        var scope=selected==0?"工坊与本项目全部 Mod":$"工坊与高亮的 {selected} 个 Mod";
        var panel=new DockPanel{Margin=new Thickness(12)};
        var head=new TextBlock{Text=$"{scope} · {(canceled?"已取消；仅显示已完成的结果":"只读检查完成")} · 不会修改工坊或重建基线。",
            TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,9)};
        DockPanel.SetDock(head,Dock.Top);panel.Children.Add(head);
        var details=new TextBox{IsReadOnly=true,Height=114,TextWrapping=TextWrapping.Wrap,
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Margin=new Thickness(0,8,0,0)};
        DockPanel.SetDock(details,Dock.Bottom);panel.Children.Add(details);
        var grid=new DataGrid{ItemsSource=results,IsReadOnly=true,AutoGenerateColumns=false,EnableRowVirtualization=true,
            CanUserAddRows=false,SelectionMode=DataGridSelectionMode.Single,HeadersVisibility=DataGridHeadersVisibility.Column};
        grid.Columns.Add(new DataGridTextColumn{Header="检查对象",Binding=new Binding(nameof(ExternalEvidence.Kind)),Width=new DataGridLength(145)});
        grid.Columns.Add(new DataGridTextColumn{Header="名称",Binding=new Binding(nameof(ExternalEvidence.Label)),Width=new DataGridLength(1,DataGridLengthUnitType.Star)});
        grid.Columns.Add(new DataGridTextColumn{Header="状态",Binding=new Binding(nameof(ExternalEvidence.Status)),Width=new DataGridLength(155)});
        grid.SelectionChanged+=(_,_)=>details.Text=(grid.SelectedItem as ExternalEvidence)?.Details??"选一项查看路径、历史及实测摘要。";
        grid.SelectedIndex=results.Count==0?-1:0;
        panel.Children.Add(grid);
        var dialog=new Window{Owner=this,Title="检查外部变更",Content=panel,FontFamily=FontFamily,
            Width=790,Height=540,MinWidth=610,MinHeight=390,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        ShowModal(dialog);
    }
}
