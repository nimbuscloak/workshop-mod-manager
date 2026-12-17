using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace WorkshopModManager;

// 设置页负责收集用户输入。更新按钮发出事件，由主窗口控制下载、确认和交接流程。
public partial class SettingsPanel : UserControl
{
    internal event Action? DataRootRequested;
    internal event Action<StorageSettings>? AdvancedRequested;
    internal event Action? UpdateSourceSaved;
    internal event Action? UpdateCheckRequested;
    internal event Action? UpdateDownloadRequested;
    internal event Action? UpdateCancelRequested;
    internal event Action? UpdateDeferRequested;
    internal event Action? UpdateSkipRequested;
    internal event Action? UpdatePageRequested;

    public SettingsPanel() => InitializeComponent();

    public void UseInstaller(Installer value)
    {
        Baselines.Text = value.Locations.Baselines;
        Cache.Text = value.Locations.Cache;
        StatePath.Text = value.Storage;
        ChangeDataRootButton.IsEnabled = !DataLocation.Overridden;
        VersionText.Text = $"当前版本 {UpgradeRecords.CurrentVersion.ToString(3)}";
        NoticesButton.IsEnabled = File.Exists(NoticesPath);
    }

    private void ChangeDataRoot(object sender, RoutedEventArgs e) => DataRootRequested?.Invoke();
    private void ChooseBaseline(object sender, RoutedEventArgs e) => Choose(Baselines);
    private void ChooseCache(object sender, RoutedEventArgs e) => Choose(Cache);
    private void Choose(TextBox box)
    {
        var dialog = new OpenFolderDialog { Title = "选择专用存储目录", InitialDirectory = box.Text };
        if (dialog.ShowDialog(Window.GetWindow(this)!) == true) box.Text = dialog.FolderName;
    }
    private void ApplyAdvanced(object sender, RoutedEventArgs e) => AdvancedRequested?.Invoke(new(Baselines.Text.Trim(), Cache.Text.Trim()));
    private void OpenBaseline(object sender, RoutedEventArgs e) => Open(Baselines);
    private void OpenCache(object sender, RoutedEventArgs e) => Open(Cache);
    private void OpenState(object sender, RoutedEventArgs e) => Open(StatePath);
    private static string NoticesPath => Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt");


    private void Open(TextBox path)
    {
        try { FileBrowser.OpenFolder(path.Text); }
        catch (Exception error) { SaveStatus.Text = error.Message; }
    }

    private void OpenNotices(object sender, RoutedEventArgs e) => OpenFile(NoticesPath);
    private void SaveUpdateSource(object sender, RoutedEventArgs e) => UpdateSourceSaved?.Invoke();
    private void CheckUpdates(object sender, RoutedEventArgs e) => UpdateCheckRequested?.Invoke();
    private void DownloadUpdate(object sender, RoutedEventArgs e) => UpdateDownloadRequested?.Invoke();
    private void CancelUpdate(object sender, RoutedEventArgs e) => UpdateCancelRequested?.Invoke();
    private void DeferUpdate(object sender, RoutedEventArgs e) => UpdateDeferRequested?.Invoke();
    private void SkipUpdate(object sender, RoutedEventArgs e) => UpdateSkipRequested?.Invoke();
    private void OpenReleasePage(object sender, RoutedEventArgs e) => UpdatePageRequested?.Invoke();

    private void OpenFile(string path)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception error) { SaveStatus.Text = error.Message; }
    }


}
