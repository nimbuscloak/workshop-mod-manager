using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace WorkshopModManager;

public partial class MainWindow
{
    private async void RebuildMod(object sender, RoutedEventArgs e)
    {
        if (SelectedMod(sender) is not { } row)
            return;
        var id = CurrentId;
        if (!await WaitForScan() || id == 0 || id != CurrentId)
            return;

        string? candidatePath = null;
        if (row.ProjectFile != null)
        {
            var source = ChooseBaselineSource();
            if (source == null)
                return;
            if (source == false && (candidatePath = PickModBaselineFile()) == null)
                return;
        }
        else if ((candidatePath = PickModBaselineFile()) == null)
            return;

        ModBaselineReview? review = null;
        string? problem = null;
        if (!await Execute(() =>
        {
            try { review = installer.InspectModBaseline(id, row.Key, candidatePath); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                problem = error.Message;
            }
        }) || id != CurrentId)
            return;
        if (review == null)
        {
            if (candidatePath != null)
            {
                Alert(problem ?? "无法读取所选的 VPKMOD 文件。");
                return;
            }
            if (!Approve($"无法读取项目中的现有副本。\n{problem}\n\n是否选择一个 VPKMOD 文件重建基线？",
                    "选择 Mod 基线文件"))
                return;
            var path = PickModBaselineFile();
            if (path == null || id != CurrentId ||
                !await Execute(() => review = installer.InspectModBaseline(id, row.Key, path)))
                return;
        }
        if (review == null || id != CurrentId)
            return;
        var version = ModVersions.Short(review.Fingerprint);
        if (Approve($"{row.Label}\n基线版次：{version}\n\n" +
                    $"文件：{review.Candidate.File}\n大小：{review.Candidate.Size:N0} 字节\n\n" +
                    "这只更新此 Mod 的项目副本和基线，不会改动工坊文件、外部原件或已安装的版次。",
                    "重建 Mod 基线"))
            await Execute(() => installer.RebuildModBaseline(id, row.Key, review));
    }

    private bool? ChooseBaselineSource()
    {
        var body = new StackPanel { Margin = new Thickness(18) };
        body.Children.Add(new TextBlock
        {
            Text = "选择用于重建此 Mod 基线的文件。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });
        var actions = new WrapPanel();
        body.Children.Add(actions);
        var dialog = new Window
        {
            Title = "重建 Mod 基线",
            Content = body,
            Owner = this,
            Background = (Brush)FindResource("WorkspaceBrush"),
            FontFamily = FontFamily,
            FontSize = FontSize,
            Width = 380,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var useCurrent = new Button
        {
            Content = "使用项目副本",
            IsDefault = true,
            Style = (Style)FindResource("PrimaryButton")
        };
        var pickOther = new Button { Content = "选择另一文件…" };
        var cancel = new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0) };
        bool reuse = true;
        useCurrent.Click += (_, _) => dialog.DialogResult = true;
        pickOther.Click += (_, _) => { reuse = false; dialog.DialogResult = true; };
        actions.Children.Add(useCurrent);
        actions.Children.Add(pickOther);
        actions.Children.Add(cancel);
        return ShowModal(dialog) == true ? reuse : null;
    }

    private string? PickModBaselineFile()
    {
        var picker = new OpenFileDialog { Title = "选择 Mod 基线文件", Filter = "CS2 VPKMOD (*.vpkmod)|*.vpkmod" };
        var restart = timer.IsEnabled;
        timer.Stop();
        try { return picker.ShowDialog(this) == true ? picker.FileName : null; }
        finally { if (restart) timer.Start(); }
    }

    private async void DeleteMod(object sender, RoutedEventArgs e)
    {
        if (SelectedMod(sender) is not { } row)
            return;
        var id = CurrentId;
        if (!await WaitForScan() || id == 0 || id != CurrentId)
            return;
        if (row.Installed)
        {
            Alert("请先卸载这个 Mod。");
            return;
        }
        if (Approve($"删除「{row.Label}」？\n\n会移除此项目中的 Mod 记录、分类和不再使用的项目副本。" +
                    "不会删除导入时的外部原件，也不会改动 Steam 工坊文件。",
                    "删除 Mod"))
            await Execute(() => installer.DeleteMod(id, row.Key));
    }
}
