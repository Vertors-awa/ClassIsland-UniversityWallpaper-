using Avalonia;
using Avalonia.Controls;\nusing Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using ClassIsland.UniversityWallpaper.Services;

namespace ClassIsland.UniversityWallpaper.Views;

[SettingsPageInfo("universitywallpaper.settings", "大学校园动态壁纸", "\uE7F4", "\uE7F4")]
public sealed class SettingsPage : SettingsPageBase
{
    private readonly LessonWallpaperService _service;
    private readonly TextBlock _status;
    private readonly ToggleSwitch _automaticSwitch;

    public SettingsPage(LessonWallpaperService service)
    {
        _service = service;
        var root = new StackPanel { Spacing = 16, Margin = new Thickness(24), MaxWidth = 900 };
        root.Children.Add(new TextBlock { Text = "大学校园动态壁纸", FontSize = 22, FontWeight = FontWeight.Bold });
        root.Children.Add(new TextBlock
        {
            Text = "课间自动展示高校校园照片；准备上课时按 ClassIsland 当前生效的提醒配置恢复原壁纸。在线内容来自 Wikidata 与 Wikimedia Commons，仅采用可识别的开放许可图片。",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.72
        });

        var autoSection = new StackPanel { Spacing = 8 };
        autoSection.Children.Add(new TextBlock { Text = "全局自动管理", FontSize = 16, FontWeight = FontWeight.SemiBold });
        autoSection.Children.Add(new TextBlock
        {
            Text = "关闭后插件不会自动切换壁纸，测试按钮也不能绕过此开关；上课状态仍优先触发原壁纸恢复。",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.68
        });
        _automaticSwitch = new ToggleSwitch { Content = "启用自动壁纸管理", IsChecked = _service.AutomaticEnabled };
        _automaticSwitch.IsCheckedChanged += (_, _) => _service.SetAutomaticEnabled(_automaticSwitch.IsChecked ?? false);
        autoSection.Children.Add(_automaticSwitch);
        root.Children.Add(autoSection);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var on = new Button { Content = "测试：开启壁纸", MinWidth = 150 };
        var off = new Button { Content = "测试：关闭壁纸", MinWidth = 150 };
        on.Click += (_, _) =>
        {
            var ok = _service.StartTest();
            _status.Text = ok
                ? "测试壁纸已开启或正在获取；进入 ClassIsland 准备上课或上课状态时会自动关闭。"
                : "开启失败：请确认全局自动管理已启用且当前不处于准备上课/上课状态。";
        };
        off.Click += (_, _) =>
        {
            var ok = _service.StopTest();
            _status.Text = ok
                ? "已关闭测试壁纸并恢复原壁纸；下一个课程状态变化时恢复自动管理。"
                : "未能恢复原壁纸；请检查日志与备份文件。";
        };
        actions.Children.Add(on);
        actions.Children.Add(off);
        root.Children.Add(actions);

        _status = new TextBlock
        {
            Text = "测试按钮受课程状态全局管理，不会屏蔽自动恢复逻辑。",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.8
        };
        root.Children.Add(_status);

        var refresh = new Button { Content = "立即获取并生成校园壁纸", HorizontalAlignment = HorizontalAlignment.Left };
        refresh.Click += async (_, _) =>
        {
            _status.Text = await _service.RefreshContentAsync()
                ? "已生成新校园壁纸。"
                : "获取失败或离线；将继续使用本地缓存。";
        };
        root.Children.Add(refresh);
        Content = new ScrollViewer { Content = root };
    }
}
