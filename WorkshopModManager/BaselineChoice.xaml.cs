using System.Windows;

namespace WorkshopModManager;

internal enum BaselineAction { Later, UseLocal, VerifySteam }

public partial class BaselineChoice : Window
{
    internal BaselineAction Action { get; private set; }

    public BaselineChoice(bool pending)
    {
        InitializeComponent();
        UseLocalButton.IsEnabled = !pending;
        RepairExplanation.Text = pending
            ? "已有针对这个项目的校验在等待完成。继续时会核对 Steam 的结果。也可到主页恢复暂存的工坊文件。"
            : "Steam 校验前会暂存当前项目的 VPK，再让 Steam 重新获取这一个项目。确认下载成功后建立基线，原先打入的外部 Mod 会从该项目移除。";
    }

    private void UseLocal(object sender, RoutedEventArgs e)
    {
        Action = BaselineAction.UseLocal;
        DialogResult = true;
    }

    private void VerifySteam(object sender, RoutedEventArgs e)
    {
        Action = BaselineAction.VerifySteam;
        DialogResult = true;
    }
}
