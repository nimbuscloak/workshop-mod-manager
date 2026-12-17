using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WorkshopModManager;
public partial class MainWindow
{
    public static readonly DependencyProperty ModLayoutProperty=DependencyProperty.Register(nameof(ModLayout),typeof(string),typeof(MainWindow),new PropertyMetadata("icons"));
    public string ModLayout { get => (string)GetValue(ModLayoutProperty);private set => SetValue(ModLayoutProperty,value); }

    private static T? Descendant<T>(DependencyObject? node) where T:DependencyObject
    {
        if(node==null)return null;
        if(node is T result)return result;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(node);i++)
            if(Descendant<T>(VisualTreeHelper.GetChild(node,i)) is T child)return child;
        return null;
    }
    private void ChangeModLayout(object sender,RoutedEventArgs e)
    {
        if(Mods==null)return;
        ModLayout=ReferenceEquals(sender,ListMode)?"list":"icons";
        if(Descendant<VirtualizingTilePanel>(Mods) is { } host)
        {
            host.TileWidth=ModLayout=="list"?0:150;host.TileHeight=ModLayout=="list"?60:150;
            if(Mods.SelectedItem is object current)Mods.ScrollIntoView(current);
        }
    }
    private void OpenModFromTile(object sender,MouseButtonEventArgs e)
    {
        if(e.ChangedButton!=MouseButton.Left || Ancestor<CheckBox>(e.OriginalSource as DependencyObject)!=null ||
           Ancestor<ListBoxItem>(e.OriginalSource as DependencyObject) is not { } box)return;
        ViewMod(box,e);e.Handled=true;
    }
    private void ModGridKeys(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Enter && Mods.SelectedItem!=null && Ancestor<ListBoxItem>(e.OriginalSource as DependencyObject)!=null)
        { ViewMod(Mods,e);e.Handled=true;return; }
        if(ModLayout!="icons" || (e.Key!=Key.Up && e.Key!=Key.Down) || Mods.SelectedIndex<0 ||
           Keyboard.Modifiers!=ModifierKeys.None || Ancestor<ListBoxItem>(e.OriginalSource as DependencyObject)==null ||
           Descendant<VirtualizingTilePanel>(Mods) is not { } host)return;
        var next=Math.Clamp(Mods.SelectedIndex+(e.Key==Key.Up?-host.Columns:host.Columns),0,Mods.Items.Count-1);
        if(next==Mods.SelectedIndex)return;
        Mods.SelectedIndex=next;Mods.ScrollIntoView(Mods.SelectedItem);
        Dispatcher.BeginInvoke(() => (Mods.ItemContainerGenerator.ContainerFromIndex(next) as ListBoxItem)?.Focus());
        e.Handled=true;
    }
}
