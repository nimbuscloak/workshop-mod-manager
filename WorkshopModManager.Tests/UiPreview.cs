using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WorkshopModManager;
internal static class UiPreview
{
    internal static void Capture(string output,ulong id)
    {
        Exception? error=null;var t=new Thread(()=>{try{Run(Path.GetFullPath(output),id);}catch(Exception ex){error=ex;}});
        t.SetApartmentState(ApartmentState.STA);t.Start();t.Join();if(error!=null)throw new Exception("WPF acceptance",error);
    }
    static void Run(string output,ulong id)
    {
        Directory.CreateDirectory(output);SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));var app=new App();app.InitializeComponent();
        // The harness already launches an isolated actual window. Do not dispatch App.Start a second time.
        var startup=typeof(App).GetMethod("Start",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
        app.Startup-=(StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler),app,startup);app.ShutdownMode=ShutdownMode.OnExplicitShutdown;
        EmbeddedTypeface.Verify(app.Resources);
        if(Environment.GetEnvironmentVariable("WORKSHOP_UI_TEST_FONT") is { Length: > 0 } source)
        {
            var uri=new Uri(Path.GetFullPath(source));
            var glyph=new GlyphTypeface(uri);
            var family=glyph.FamilyNames.TryGetValue(System.Globalization.CultureInfo.GetCultureInfo("en-US"),out var english)
                ? english : glyph.FamilyNames.Values.First();
            var resource=new FontFamily(new Uri(Path.GetDirectoryName(source)!+Path.DirectorySeparatorChar), "./#"+family);
            app.Resources["AppTextFont"]=resource;
            app.Resources[SystemFonts.MessageFontFamilyKey]=resource;
            var tf=new Typeface(resource,FontStyles.Normal,FontWeights.Normal,FontStretches.Normal);
            if(!tf.TryGetGlyphTypeface(out var actual) || !actual.FontUri.LocalPath.Equals(uri.LocalPath,StringComparison.OrdinalIgnoreCase))
                throw new Exception("Preview font did not resolve to exact supplied file.");
            Console.WriteLine("Verified proof font: "+family+" "+actual.FontUri.LocalPath);
        }
        var narrowProof=Environment.GetEnvironmentVariable("WORKSHOP_UI_TEST_NARROW")=="1";
        var w=new MainWindow{Width=narrowProof?860:1152,Height=narrowProof?620:790,Left=-30000,Top=-30000,ShowActivated=false,ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.Manual};w.Show();
        void Pump(){var frame=new DispatcherFrame();w.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>frame.Continue=false));Dispatcher.PushFrame(frame);}
        void Wait(Func<bool> ok){var end=DateTime.UtcNow.AddSeconds(60);do{Pump();if(ok())return;Thread.Sleep(20);}while(DateTime.UtcNow<end);throw new Exception("UI timeout: "+w.ActivityText.Text);}
        void Shot(string name){Pump();var el=(FrameworkElement)w.Content;if(el is Panel panel)panel.Background=w.Background;el.UpdateLayout();var width=(int)Math.Ceiling(el.ActualWidth);var height=(int)Math.Ceiling(el.ActualHeight);
            if(width<780||height<480)throw new Exception("Empty WPF layout");var vis=new DrawingVisual();using(var drawing=vis.RenderOpen()){drawing.DrawRectangle(w.Background,null,new Rect(0,0,width+24,height+18));drawing.DrawRectangle(new VisualBrush(el),null,new Rect(12,9,width,height));}
            var im=new RenderTargetBitmap(width+24,height+18,96,96,PixelFormats.Pbgra32);im.Render(vis);
            var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(im));using var stream=File.Create(Path.Combine(output,name+".png"));png.Save(stream);}
        
        Wait(()=>w.ActivityText.Text.Contains("Steam")&&w.AuditAllButton.IsEnabled&&w.Mods.Items.Count==7);
        if(w.Navigation.Items.Count!=3 || w.ModsPage.Visibility!=Visibility.Visible || w.TitleText.Text.Length==0)
            throw new Exception("Combined startup workspace unavailable");
        var rec=Path.Combine(Environment.GetEnvironmentVariable("WORKSHOP_MOD_DATA")!,id.ToString(),"state.json");var before=File.ReadAllBytes(rec);
        if (w.GuideBanner.Visibility != Visibility.Visible || ((ListBoxItem)w.Navigation.Items[0]).Content?.ToString() != "Mod 管理")
            throw new Exception("Optional first-run introduction or Mod management name absent.");
        var modeDistance = w.ListMode.TranslatePoint(new Point(0,0), w.LayoutActions).X -
            w.TileMode.TranslatePoint(new Point(0,0), w.LayoutActions).X;
        if (modeDistance < 40 || modeDistance > 75) throw new Exception("The two view modes are not compact and visibly distinct.");
        Console.WriteLine($"PASS · 视图切换：图标和列表距离 {modeDistance:F0} DIP。");
        Shot("01-Workspace");
        w.GuideSkipButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (w.GuideBanner.Visibility != Visibility.Collapsed || !File.ReadAllBytes(rec).SequenceEqual(before))
            throw new Exception("Skipping the guide touched a project or did not dismiss.");
        if (!narrowProof)
        {
            w.Navigation.SelectedIndex = 2;
            var shown = false;
            var finish = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
            finish.Tick += (_, _) =>
            {
                var window = w.OwnedWindows.OfType<Window>().FirstOrDefault(it => it.Title == "入门指南");
                if (window == null) return;
                finish.Stop();
                shown = window.Content is StackPanel items && items.Children.OfType<TextBlock>().Count() == 4;
                window.Close();
            };
            finish.Start();
            w.GuideReopenButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            w.Navigation.SelectedIndex = 0;
            if (!shown || !File.ReadAllBytes(rec).SequenceEqual(before)) throw new Exception("Guide failed to re-open or touched project state.");
        }
        w.AuditAllButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));string State(object r)=>r.GetType().GetProperty("AuditState")?.GetValue(r)?.ToString()??"";
        Wait(()=>w.Mods.Items.Cast<object>().All(r=>State(r)!="Unchecked"));var states=w.Mods.Items.Cast<object>().Select(State).ToHashSet();
        if(!states.SetEquals(["Match","Mismatch","Missing"])||!File.ReadAllBytes(rec).SequenceEqual(before))throw new Exception("Incorrect or mutating UI verification");
        Shot("02-Icon-grid");
        w.Mods.SelectedIndex=0;Wait(()=>w.ModDetails.Visibility==Visibility.Visible);
        if (w.SingleInstallButton.Visibility != Visibility.Visible || !w.SingleInstallButton.IsEnabled ||
            w.SingleUninstallButton.Visibility != Visibility.Visible || w.SingleUninstallButton.IsEnabled)
            throw new Exception("Single install/uninstall are not both visible and correctly gated.");
        Shot("03-Selected-preview");

        Console.WriteLine(FormattableString.Invariant($"HUD {(narrowProof?"narrow native":"common")}: header={w.ModHeader.ActualHeight:F0}, grid={w.Mods.ActualHeight:F0}, h={w.ActualHeight:F0}"));
        if(narrowProof){w.Close();return;}
        Exception? externalPanelError=null;
        bool displayedExternal=false;
        var closePicker=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(50)};
        closePicker.Tick+=(_,_)=>{
            var d=w.OwnedWindows.OfType<Window>().FirstOrDefault(a=>a.Title=="检查外部变更");
            if(d==null)return;
            try{
                var grid=(d.Content as DockPanel)?.Children.OfType<DataGrid>().FirstOrDefault();
                if(grid==null||!grid.Items.Cast<object>().OfType<ExternalEvidence>().Any(x=>x.Kind=="工坊索引") ||
                   !grid.Items.Cast<object>().OfType<ExternalEvidence>().Any(x=>x.Kind=="外部导入原件"))
                    throw new Exception("External results not bound to the dialog");
            }catch(Exception ex){externalPanelError=ex;}
            finally{displayedExternal=true;closePicker.Stop();d.Close();}
        };
        closePicker.Start();
        w.ExternalCheckButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Wait(()=>displayedExternal);
        if(externalPanelError!=null)throw externalPanelError;
        if(!File.ReadAllBytes(rec).SequenceEqual(before))throw new Exception("The UI external check modified state");
        Console.WriteLine("PASS · real external button opens separate workshop and origin evidence; project record byte-identical.");

        w.ListMode.IsChecked=true;Wait(()=>w.ModLayout=="list");Shot("04-Compact-list");w.TileMode.IsChecked=true;
        w.Mods.SelectedItem=null;
        // Exercise the actual cancel control while hashing a deliberately enlarged isolated test package.
        var state=System.Text.Json.JsonDocument.Parse(before);
        var package=state.RootElement.GetProperty("PackageInfo").EnumerateObject().First().Value.GetProperty("File").GetString()!;
        using(var grow=File.Open(package,FileMode.Open,FileAccess.Write,FileShare.None)){grow.SetLength(grow.Length+16*1024*1024);}
        w.AuditAllButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Wait(()=>w.CancelAuditButton.Visibility==Visibility.Visible);
        w.CancelAuditButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Wait(()=>w.CancelAuditButton.Visibility==Visibility.Collapsed && w.ActivityText.Text.Contains("已取消核验"));
        if(!File.ReadAllBytes(rec).SequenceEqual(before))throw new Exception("Cancel path mutated state");
        w.Width=860;w.Height=620;
        w.Mods.SelectedIndex=0;Shot("05-Workspace-narrow");
        Console.WriteLine(FormattableString.Invariant($"HUD narrow: header={w.ModHeader.ActualHeight:F0}, grid={w.Mods.ActualHeight:F0}, h={w.ActualHeight:F0}"));
        w.Mods.SelectedItem=null;w.Width=1152;w.Height=790;
        
        w.Navigation.SelectedIndex=1;Shot("06-Settings");w.Navigation.SelectedIndex=2;Shot("07-About");
        w.Navigation.SelectedIndex=0;
        var mods=w.Mods.ItemsSource;
        // Confirm actual row realization is bounded in this very DataGrid and its parent layout.
        w.Mods.ItemsSource=Enumerable.Range(0,400).Select(x=>x.ToString()).ToArray();Pump();w.Mods.UpdateLayout();
        if(w.Mods.ItemContainerGenerator.ContainerFromIndex(0)==null || w.Mods.ItemContainerGenerator.ContainerFromIndex(399)!=null)
            throw new Exception("Grid failed to realize only visible rows");
        w.Mods.ScrollIntoView(w.Mods.Items[399]);Pump();w.Mods.UpdateLayout();
        if(w.Mods.ItemContainerGenerator.ContainerFromIndex(399)==null || w.Mods.ItemContainerGenerator.ContainerFromIndex(0)!=null)
            throw new Exception("Grid failed to recycle to last tile");
        w.Mods.ItemsSource=mods;
        var storage=Environment.GetEnvironmentVariable("WORKSHOP_MOD_DATA")!;
        var steam=new SteamLibrary(Environment.GetEnvironmentVariable("WORKSHOP_MOD_STEAM_ROOT")!);
        var item=steam.Resolve(id);
        var ins=new Installer(storage,steam.Resolve,_=>{});
        var installedDemo=ins.Read(id);
        var demoKey=installedDemo.Imported[0];
        installedDemo.Installed=new(item.Version,installedDemo.Baseline!.IndexId,[],[demoKey]);
        installedDemo.Selected.RemoveAll(k => string.Equals(k, demoKey, StringComparison.OrdinalIgnoreCase));
        ins.Save(id,installedDemo);
        w.Navigation.SelectedIndex=1;w.Navigation.SelectedIndex=0;w.Mods.SelectedItem=w.Mods.Items.Cast<object>().Single(r => r.GetType().GetProperty("Key")!.GetValue(r)?.Equals(demoKey)==true);
        Wait(()=>w.SingleUninstallButton.IsEnabled && w.InstallButton.IsEnabled && !w.UninstallButton.IsEnabled);
        if (!w.UninstallButton.Content.ToString()!.Contains("（0）") || w.SingleInstallButton.IsEnabled)
            throw new Exception("Highlight still triggered batch removal.");
        installedDemo.Selected.Add(demoKey);
        ins.Save(id,installedDemo);
        w.Navigation.SelectedIndex=1;w.Navigation.SelectedIndex=0;
        Wait(()=>w.UninstallButton.IsEnabled && w.InstallButton.IsEnabled);
        if (!w.UninstallButton.Content.ToString()!.Contains("（1）") ||
            w.BatchActions.Children.IndexOf(w.InstallButton) != w.BatchActions.Children.IndexOf(w.InvertButton)+1 ||
            w.BatchActions.Children.IndexOf(w.UninstallButton) != w.BatchActions.Children.IndexOf(w.InstallButton)+1)
            throw new Exception("Batch actions do not share the select/invert group.");
        Shot("08-Primary-actions");
        var repair=WorkshopRepair.Prepare(storage,item,DateTime.Now,0);
        w.Navigation.SelectedIndex=1;w.Navigation.SelectedIndex=0;
        Wait(()=>w.RestoreWorkshopButton.Visibility==Visibility.Visible && !w.InstallButton.IsEnabled && w.ProtectionInfoButton.IsEnabled);
        if(w.BaselineButton.IsEnabled||w.UninstallButton.IsEnabled||w.SingleInstallButton.IsEnabled||w.SingleUninstallButton.IsEnabled)
            throw new Exception("Parallel write stayed enabled during protection");
        Shot("09-Restore-protection");
        WorkshopRepair.RestoreFiles(storage,id,repair);
        w.Navigation.SelectedIndex=1;w.Navigation.SelectedIndex=0;
        Wait(()=>w.RestoreWorkshopButton.Visibility==Visibility.Collapsed && w.InstallButton.IsEnabled);
        var recording=File.ReadAllBytes(rec);File.WriteAllText(rec,"{broken");
        w.Navigation.SelectedIndex=1;w.Navigation.SelectedIndex=0;
        Wait(()=>!w.InstallButton.IsEnabled && w.ProtectionInfoButton.IsEnabled);
        File.WriteAllBytes(rec,recording);
        w.Navigation.SelectedIndex=1;w.Navigation.SelectedIndex=0;
        Wait(()=>w.InstallButton.IsEnabled);

        var original=ins.Read(id);var template=original.PackageInfo.Values.First();
        var stress=new ProjectState{ObservedDirectory=item.Directory,ObservedVersion=item.Version,Baseline=original.Baseline};
        var legacy=Directory.CreateDirectory(Path.Combine(storage,id.ToString(),"packages")).FullName;
        for(var i=0;i<1000;i++)
        {
            var bytes=System.Text.Encoding.UTF8.GetBytes($"package-metadata-fixture-{i:X4}");
            var sha=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            var file=Path.Combine(legacy,sha+".vpkmod");File.WriteAllBytes(file,bytes);
            var key=$"perf_{i:X4}";
            stress.Imported.Add(key);stress.PackageInfo[key]=template with{ File=file,Name=key,Size=bytes.Length,HasCover=false,OriginalFile=null };
        }
        void ScanFixture(int count)
        {
            var stateForSpeed=new ProjectState{Baseline=stress.Baseline,ObservedDirectory=item.Directory,ObservedVersion=item.Version,
                Imported=stress.Imported.Take(count).ToList()};
            foreach(var key in stateForSpeed.Imported)stateForSpeed.PackageInfo[key]=stress.PackageInfo[key];
            ins.Save(id,stateForSpeed);
            w.Navigation.SelectedIndex=1;w.Navigation.SelectedIndex=0;
            w.ActivityText.Text="UI test · refresh pending";w.RefreshFileDisplayButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(()=>w.ActivityText.Text.Contains("已刷新文件状态")&&w.Mods.Items.Count==count);
            var cold=w.DisplayMetadataProbes;
            if(cold!=count+1)throw new Exception($"Cold display {count}: {cold} probes, expected {count+1}");
            for(var i=0;i<3;i++)
            {
                w.SearchText.Text=$"perf_000{i:X}";Wait(()=>w.Mods.Items.Count==1);
                w.SearchText.Text="";Wait(()=>w.Mods.Items.Count==count);
            }
            if(w.DisplayMetadataProbes!=cold)throw new Exception("Pure search touched disk metadata");
            Console.WriteLine($"PASS · actual WPF {count} unique packages: {cold} cold file probes (incl. one workshop baseline); zero added for six search changes.");
        }
        ScanFixture(400);ScanFixture(1000);
        File.Delete(stress.PackageInfo[stress.Imported[0]].File);
        w.ActivityText.Text="UI test · refresh pending";w.RefreshFileDisplayButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Wait(()=>w.Mods.Items.Cast<object>().First().GetType().GetProperty("Status")?.GetValue(w.Mods.Items[0])?.ToString()=="待重建基线");
        Console.WriteLine("PASS · manual refresh observes removed package without granting any write.");
        w.Close();
        Console.WriteLine("PASS WPF merged workspace, icon grid, preview side panel, compact mode, Verify All click, 3 expected outcomes, byte-identical state file, virtualized 400 rows, actual Cancel click preserved state; repair and corrupt-record gates leave recovery reachable and both write buttons disabled.");
    }
}
