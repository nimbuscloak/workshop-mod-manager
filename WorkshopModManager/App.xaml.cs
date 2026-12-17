using System.Resources;
using System.Threading;
using System.Windows;

namespace WorkshopModManager;

public partial class App : Application
{
    private Mutex? instance;
    private bool ownsMutex;

    // WPF 启动入口。先取得单实例锁，再恢复中断的程序更新并准备用户记录，最后打开主窗口。
    private void Start(object sender, StartupEventArgs e)
    {
        if (e.Args is ["--verify-launch", .. var resources])
        {
            VerifyRelease(resources);
            return;
        }
        instance = new Mutex(true, @"Local\WorkshopModManager.01", out ownsMutex);
        if (!ownsMutex)
        {
            MessageBox.Show("工坊 Mod 管理器已经打开。", "工坊 Mod 管理器");
            Shutdown();
            return;
        }
        try
        {
            if (UpdateStage.ResumeIfInterrupted())
            {
                Shutdown();
                return;
            }
            var configured = DataLocation.Configured;
            try
            {
                var data = UpgradeRecords.DataDirectory;
                DataLocation.CheckDestination(data, AppContext.BaseDirectory);
                StorageSettings.CheckReadable(data);
                UpgradeRecords.Prepare(data, UpgradeRecords.CurrentVersion);
            }
            catch (Exception error)
            {
                ShowStorageStartupFailure(configured, error);
                Shutdown(1);
                return;
            }
            MainWindow = new MainWindow(e.Args is ["--offer-data-root", var requested] ? requested : null);
            MainWindow.Show();
        }
        catch (Exception error)
        {
            MessageBox.Show($"无法打开程序数据。\n\n{error.Message}", "工坊 Mod 管理器", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private static void ShowStorageStartupFailure(string configured, Exception error)
    {
        var detail = $"无法打开当前数据目录：\n{configured}\n\n{error.Message}";
        try
        {
            if (DataLocation.Previous is { } previous && !DataLocation.Same(previous, configured))
            {
                var recovery = DataTransfer.CheckStartupReturn(configured, previous, AppContext.BaseDirectory);
                var result = MessageBox.Show(detail + $"\n\n上次可用目录：\n{recovery.Previous}\n\n" +
                    "可以切回上次可用目录。不会覆盖或搬动任何现有数据；选择「是」后请重新打开程序。",
                    "工坊 Mod 管理器 · 数据目录", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (result == MessageBoxResult.Yes)
                    DataLocation.ReturnToPrevious(recovery, AppContext.BaseDirectory);
                return;
            }
        }
        catch (Exception recoveryError)
        {
            detail += "\n\n不宜切回上次目录：" + recoveryError.Message;
        }
        MessageBox.Show(detail + "\n\n活动目录没有更改。请恢复该目录的访问权限或设置后重试。",
            "工坊 Mod 管理器 · 数据目录", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    // 打包脚本用最终 EXE 执行这条路径，检查界面资源，并在不显示窗口的情况下创建主窗口。
    private void VerifyRelease(string[] expectedResources)
    {
        try
        {
            using var stream = typeof(App).Assembly.GetManifestResourceStream("WorkshopModManager.g.resources")
                ?? throw new InvalidDataException("缺少程序界面资源。");
            using var reader = new ResourceReader(stream);
            var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries = reader.GetEnumerator();
            while (entries.MoveNext())
                available.Add((string)entries.Key);
            foreach (var resource in expectedResources)
                if (!available.Contains(resource))
                    throw new InvalidDataException($"缺少程序界面资源 {resource}。");
            EmbeddedTypeface.Verify(Resources);
            MainWindow = new MainWindow();
            Shutdown(0);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            Shutdown(1);
        }
    }

    private void Stop(object sender, ExitEventArgs e)
    {
        if (ownsMutex)
            instance?.ReleaseMutex();
        instance?.Dispose();
    }
}
