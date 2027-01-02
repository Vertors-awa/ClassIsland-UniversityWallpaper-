using System.Threading.Tasks;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Windows.Media.Imaging;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Media;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using ClassIsland.UniversityWallpaper.Services;

namespace ClassIsland.UniversityWallpaper.Views;

[SettingsPageInfo("universitywallpaper.settings", "大学校园动态壁纸", "\uE7F4", "\uE7F4")]
public sealed class SettingsPage : SettingsPageBase
{
    private readonly LessonWallpaperService _service;
    private readonly PluginSettings _settings;
    private readonly RemoteConfigurationService _remoteConfiguration;
    private readonly WallpaperTransitionService _transitions;
    private readonly PublishedResourceService _publishedResources;
    private readonly CampusContentService _campusContent;
    private readonly StackPanel _wallpaperLibrary = new() { Spacing = 8 };
    private readonly ProgressBar _profileProgress = new() { Minimum = 0, Maximum = 1, Value = 0, Height = 10 };
    private readonly TextBlock _profileProgressText = new() { Text = "尚未开始主体配置任务。", TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _modelStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status;
    private readonly ToggleSwitch _automaticSwitch;
    private readonly StackPanel _sourceList;
    private bool _updatingPersonalOfficialSwitch;

    public SettingsPage(LessonWallpaperService service, PluginSettings settings, RemoteConfigurationService remoteConfiguration, WallpaperTransitionService transitions, PublishedResourceService publishedResources, CampusContentService campusContent)
    {
        _service = service;
        _settings = settings;
        _remoteConfiguration = remoteConfiguration;
        _transitions = transitions;
        _publishedResources = publishedResources;
        _campusContent = campusContent;
        _status = new TextBlock { Text = "测试按钮受课程状态全局管理，不会屏蔽自动恢复逻辑。", TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
        var root = new StackPanel { Spacing = 16, Margin = new Thickness(24), MaxWidth = 900, Background = new SolidColorBrush(Color.FromRgb(18, 27, 42)) };
        root.Children.Add(new TextBlock { Text = "大学校园动态壁纸", FontSize = 22, FontWeight = FontWeight.Bold });
        root.Children.Add(new TextBlock
        {
            Text = "课间自动展示高校校园照片；准备上课时按 ClassIsland 当前生效的提醒配置恢复原壁纸。首次启动使用内置高校目录；可配置国内网站、RSS/Atom 和 JSON API 图片来源。",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.72
        });

        var resourceSection = new StackPanel { Spacing = 8 };
        resourceSection.Children.Add(new TextBlock { Text = "预制高校资源包", FontSize = 16, FontWeight = FontWeight.SemiBold });
        var resourceStatus = new TextBlock { Text = _publishedResources.Status, TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
        var updateResources = new Button { Content = "手动检查并更新资源包" };
        updateResources.Click += async (_, _) =>
        {
            updateResources.IsEnabled = false;
            try { resourceStatus.Text = await _publishedResources.RefreshNowAsync(); }
            finally { updateResources.IsEnabled = true; }
        };
        resourceSection.Children.Add(resourceStatus);
        resourceSection.Children.Add(updateResources);
        root.Children.Add(resourceSection);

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

        var internationalSwitch = new ToggleSwitch
        {
            Content = "启用国际来源（Wikidata 高校目录补充 / Wikimedia Commons 图片）",
            IsChecked = _settings.Data.EnableInternationalSources
        };
        internationalSwitch.IsCheckedChanged += (_, _) =>
        {
            _settings.Data.EnableInternationalSources = internationalSwitch.IsChecked ?? false;
            _settings.Save();
            _status.Text = _settings.Data.EnableInternationalSources
                ? "国际来源已启用；若当前网络无法访问，将自动跳过并保留本地目录。"
                : "国际来源已关闭；仅使用内置/缓存高校目录和自定义图片来源。";
        };
        root.Children.Add(internationalSwitch);

        var personalOfficialSwitch = new ToggleSwitch
        {
            Content = "启用高校官网 / MonoRoll 等仅本机使用来源（无公开再分发许可或仅非商业许可）",
            IsChecked = _settings.Data.EnablePersonalUseOfficialImages
        };
        personalOfficialSwitch.IsCheckedChanged += async (_, _) =>
        {
            if (_updatingPersonalOfficialSwitch) return;
            if (personalOfficialSwitch.IsChecked != true)
            {
                _settings.Data.EnablePersonalUseOfficialImages = false;
                _settings.Save();
                _status.Text = "特殊来源已关闭；本地已缓存壁纸不会删除。";
                return;
            }

            if (!_settings.Data.SpecialResourceDisclaimerAccepted)
            {
                var accepted = await ShowSpecialResourceDisclaimerAsync();
                if (!accepted)
                {
                    _updatingPersonalOfficialSwitch = true;
                    personalOfficialSwitch.IsChecked = false;
                    _updatingPersonalOfficialSwitch = false;
                    _status.Text = "未同意免责声明，特殊资源保持关闭，未下载特殊资源索引。";
                    return;
                }
                _settings.Data.SpecialResourceDisclaimerAccepted = true;
                _settings.Save();
            }

            personalOfficialSwitch.IsEnabled = false;
            try
            {
                _status.Text = "已同意免责声明，正在获取独立特殊资源索引…";
                var result = await _publishedResources.RefreshSpecialIndexNowAsync();
                if (!result.Success)
                {
                    _updatingPersonalOfficialSwitch = true;
                    personalOfficialSwitch.IsChecked = false;
                    _updatingPersonalOfficialSwitch = false;
                    _settings.Data.EnablePersonalUseOfficialImages = false;
                    _settings.Save();
                    _status.Text = result.Status + "；特殊来源保持关闭。";
                    return;
                }

                _settings.Data.EnablePersonalUseOfficialImages = true;
                _settings.Data.UsePersonalUseSourcesNextRefresh = true;
                _settings.Save();
                _status.Text = result.Status + " 已启用特殊来源；图片按需从原始来源获取并仅缓存于本机。";
            }
            finally { personalOfficialSwitch.IsEnabled = true; }
        };
        root.Children.Add(personalOfficialSwitch);

        var admissionsSwitch = new ToggleSwitch
        {
            Content = "启用省级教育考试院 / 招生考试院目录发现（31 个省级来源）",
            IsChecked = _settings.Data.EnableProvincialAdmissionsSources
        };
        admissionsSwitch.IsCheckedChanged += (_, _) =>
        {
            _settings.Data.EnableProvincialAdmissionsSources = admissionsSwitch.IsChecked ?? false;
            _settings.Save();
            _status.Text = _settings.Data.EnableProvincialAdmissionsSources
                ? "已启用省级招考机构目录发现；将分批扫描，网络失败时保留缓存。"
                : "已关闭省级招考机构目录发现；现有缓存高校目录仍保留。";
        };
        root.Children.Add(admissionsSwitch);

        root.Children.Add(new TextBlock { Text = "高校分类显示", FontSize = 18, FontWeight = FontWeight.SemiBold });
        root.Children.Add(new TextBlock
        {
            Text = "选择壁纸轮换时参与抽取的高校类别。985高校单独归入985类，不会重复计入211类；其它类包含不属于985/211的高校。",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.72
        });
        var show985 = new ToggleSwitch { Content = "显示985高校", IsChecked = _settings.Data.Show985Universities };
        var show211 = new ToggleSwitch { Content = "显示211高校（不含985）", IsChecked = _settings.Data.Show211Universities };
        var showOther = new ToggleSwitch { Content = "显示其它高校", IsChecked = _settings.Data.ShowOtherUniversities };
        show985.IsCheckedChanged += (_, _) => { _settings.Data.Show985Universities = show985.IsChecked ?? false; _settings.Save(); };
        show211.IsCheckedChanged += (_, _) => { _settings.Data.Show211Universities = show211.IsChecked ?? false; _settings.Save(); };
        showOther.IsCheckedChanged += (_, _) => { _settings.Data.ShowOtherUniversities = showOther.IsChecked ?? false; _settings.Save(); };
        root.Children.Add(show985);
        root.Children.Add(show211);
        root.Children.Add(showOther);

        root.Children.Add(new TextBlock { Text = "GitHub 远程配置", FontSize = 18, FontWeight = FontWeight.SemiBold });
        root.Children.Add(new TextBlock
        {
            Text = "从本插件 GitHub 仓库拉取高校目录、远程图片来源及其优先级、附加图片标题拒绝规则。配置通过校验后自动热更新；远程配置不能修改本地功能开关、个人设置或凭据。关闭后停止应用远程配置，继续使用本地配置和最后生成的壁纸。",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.72
        });
        var remoteSwitch = new ToggleSwitch
        {
            Content = "启用 GitHub 远程配置（可随时关闭）",
            IsChecked = _remoteConfiguration.IsEnabled
        };
        var remoteStatus = new TextBlock
        {
            Text = _remoteConfiguration.Status + $"\n当前配置：{_remoteConfiguration.ActiveVersion}（修订号 {_remoteConfiguration.ActiveRevision}）",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.8
        };
        remoteSwitch.IsCheckedChanged += async (_, _) =>
        {
            _settings.Data.RemoteConfigurationEnabled = remoteSwitch.IsChecked ?? false;
            _settings.Save();
            if (!_settings.Data.RemoteConfigurationEnabled)
            {
                remoteStatus.Text = "远程配置已关闭；本地设置、高校目录和图片来源继续可用。";
                return;
            }
            remoteStatus.Text = "正在检查 GitHub 远程配置…";
            remoteStatus.Text = await _remoteConfiguration.CheckNowAsync();
            remoteStatus.Text += $"\n当前配置：{_remoteConfiguration.ActiveVersion}（修订号 {_remoteConfiguration.ActiveRevision}）";
        };
        var checkRemote = new Button { Content = "立即检查并热更新", HorizontalAlignment = HorizontalAlignment.Left };
        checkRemote.Click += async (_, _) =>
        {
            if (!_remoteConfiguration.IsEnabled)
            {
                remoteStatus.Text = "远程配置已关闭。请先启用远程配置，再执行检查。";
                return;
            }
            checkRemote.IsEnabled = false;
            try
            {
                remoteStatus.Text = await _remoteConfiguration.CheckNowAsync();
                remoteStatus.Text += $"\n当前配置：{_remoteConfiguration.ActiveVersion}（修订号 {_remoteConfiguration.ActiveRevision}）";
            }
            finally { checkRemote.IsEnabled = true; }
        };
        root.Children.Add(remoteSwitch);
        root.Children.Add(checkRemote);
        root.Children.Add(remoteStatus);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var on = new Button { Content = "测试：开启壁纸", MinWidth = 150 };
        var off = new Button { Content = "测试：关闭壁纸", MinWidth = 150 };
        on.Click += async (_, _) =>
        {
            on.IsEnabled = false;
            _status.Text = "正在获取校园图片并尝试切换壁纸…";
            try { _status.Text = await _service.StartTestAsync(); }
            catch (Exception ex) { _status.Text = "开启失败：" + ex.Message; }
            finally { on.IsEnabled = true; }
        };
        off.Click += (_, _) =>
        {
            var ok = _service.StopTest();
            _status.Text = ok ? "已关闭测试壁纸并恢复原壁纸；下一个课程状态变化时恢复自动管理。" : "未能恢复原壁纸；请检查日志与备份文件。";
        };
        actions.Children.Add(on); actions.Children.Add(off); root.Children.Add(actions);
        root.Children.Add(_status);

        root.Children.Add(new TextBlock { Text = "主体突出素材与壁纸库", FontSize = 18, FontWeight = FontWeight.SemiBold });
        root.Children.Add(new TextBlock
        {
            Text = "主体素材由 GitHub Actions 预处理并随资源包发布。插件不再下载或运行分割模型；没有主体素材时自动使用普通平滑淡化。",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.72
        });
        _modelStatus.Text = _transitions.GetModelStatus();
        root.Children.Add(_modelStatus);

        var effectSection = new StackPanel { Spacing = 8 };
        effectSection.Children.Add(new TextBlock { Text = "切换效果与文字布局", FontSize = 16, FontWeight = FontWeight.SemiBold });
        var subjectSwitch = new ToggleSwitch
        {
            Content = "启用主体突出切换效果（关闭后使用普通平滑淡化）",
            IsChecked = _settings.Data.EnableSubjectProminence
        };
        subjectSwitch.IsCheckedChanged += (_, _) =>
        {
            _settings.Data.EnableSubjectProminence = subjectSwitch.IsChecked ?? false;
            _settings.Save();
        };
        effectSection.Children.Add(subjectSwitch);

        var lockSwitch = new ToggleSwitch
        {
            Content = "锁定手动文字位置（关闭时自动根据主体位置避让）",
            IsChecked = _settings.Data.TextPositionLocked
        };
        var layoutNames = new[] { "自动避让", "左上", "右上", "左下", "右下", "自由拖动" };
        var layoutModes = new[] { "auto", "top-left", "top-right", "bottom-left", "bottom-right", "manual" };
        var layoutCombo = new ComboBox
        {
            ItemsSource = layoutNames,
            SelectedIndex = Math.Max(0, Array.IndexOf(layoutModes, _settings.Data.TextLayoutMode))
        };
        lockSwitch.IsCheckedChanged += (_, _) =>
        {
            _settings.Data.TextPositionLocked = lockSwitch.IsChecked ?? false;
            if (!_settings.Data.TextPositionLocked)
            {
                _settings.Data.TextLayoutMode = "auto";
                layoutCombo.SelectedIndex = 0;
            }
            else if (_settings.Data.TextLayoutMode == "auto")
            {
                _settings.Data.TextLayoutMode = "bottom-left";
                layoutCombo.SelectedIndex = 3;
            }
            _settings.Save();
        };
        layoutCombo.SelectionChanged += (_, _) =>
        {
            if (layoutCombo.SelectedIndex < 0 || layoutCombo.SelectedIndex >= layoutModes.Length) return;
            _settings.Data.TextLayoutMode = layoutModes[layoutCombo.SelectedIndex];
            if (_settings.Data.TextLayoutMode == "auto")
            {
                _settings.Data.TextPositionLocked = false;
                lockSwitch.IsChecked = false;
                _settings.Save();
                return;
            }
            _settings.Data.TextPositionLocked = true;
            lockSwitch.IsChecked = true;
            if (_settings.Data.TextLayoutMode == "top-left") { _settings.Data.ManualTextPositionX = 0.04; _settings.Data.ManualTextPositionY = 0.06; }
            if (_settings.Data.TextLayoutMode == "top-right") { _settings.Data.ManualTextPositionX = 0.54; _settings.Data.ManualTextPositionY = 0.06; }
            if (_settings.Data.TextLayoutMode == "bottom-left") { _settings.Data.ManualTextPositionX = 0.04; _settings.Data.ManualTextPositionY = 0.60; }
            if (_settings.Data.TextLayoutMode == "bottom-right") { _settings.Data.ManualTextPositionX = 0.54; _settings.Data.ManualTextPositionY = 0.60; }
            _settings.Save();
        };
        effectSection.Children.Add(lockSwitch);
        effectSection.Children.Add(new TextBlock { Text = "手动预设位置", Opacity = 0.75 });
        effectSection.Children.Add(layoutCombo);

        var positionPreview = new Canvas
        {
            Width = 420, Height = 236, ClipToBounds = true,
            Background = new SolidColorBrush(Color.FromRgb(44, 59, 78))
        };
        var previewHint = new TextBlock
        {
            Text = "校园壁纸预览 · 拖动玻璃面板调整位置",
            Foreground = Brushes.White, Opacity = 0.65,
            Margin = new Thickness(12, 10, 0, 0)
        };
        positionPreview.Children.Add(previewHint);
        var previewPanel = new Border
        {
            Width = 174, Height = 82, CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(Color.FromArgb(205, 20, 32, 50)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(125, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = "高校名称\n所在地 · 校园简介",
                Foreground = Brushes.White, FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center
            }
        };
        Canvas.SetLeft(previewPanel, Math.Clamp(_settings.Data.ManualTextPositionX * 420, 0, 246));
        Canvas.SetTop(previewPanel, Math.Clamp(_settings.Data.ManualTextPositionY * 236, 0, 154));
        positionPreview.Children.Add(previewPanel);
        layoutCombo.SelectionChanged += (_, _) =>
        {
            Canvas.SetLeft(previewPanel, Math.Clamp(_settings.Data.ManualTextPositionX * 420, 0, 246));
            Canvas.SetTop(previewPanel, Math.Clamp(_settings.Data.ManualTextPositionY * 236, 0, 154));
        };
        var dragging = false;
        var dragOffset = new Point();
        previewPanel.PointerPressed += (_, e) =>
        {
            dragging = true;
            dragOffset = e.GetPosition(previewPanel);
            e.Pointer.Capture(previewPanel);
            _settings.Data.TextPositionLocked = true;
            _settings.Data.TextLayoutMode = "manual";
            lockSwitch.IsChecked = true;
            layoutCombo.SelectedIndex = 5;
            e.Handled = true;
        };
        previewPanel.PointerMoved += (_, e) =>
        {
            if (!dragging) return;
            var point = e.GetPosition(positionPreview);
            var left = Math.Clamp(point.X - dragOffset.X, 0, positionPreview.Width - previewPanel.Width);
            var top = Math.Clamp(point.Y - dragOffset.Y, 0, positionPreview.Height - previewPanel.Height);
            Canvas.SetLeft(previewPanel, left);
            Canvas.SetTop(previewPanel, top);
            _settings.Data.ManualTextPositionX = left / positionPreview.Width;
            _settings.Data.ManualTextPositionY = top / positionPreview.Height;
        };
        previewPanel.PointerReleased += (_, e) =>
        {
            if (!dragging) return;
            dragging = false;
            e.Pointer.Capture(null);
            _settings.Data.TextPositionLocked = true;
            _settings.Data.TextLayoutMode = "manual";
            _settings.Save();
            e.Handled = true;
        };
        effectSection.Children.Add(positionPreview);
        effectSection.Children.Add(new TextBlock { Text = "拖动预览中的玻璃面板即可保存相对坐标；解锁后会恢复主体自适应避让。", TextWrapping = TextWrapping.Wrap, Opacity = 0.72 });
        root.Children.Add(effectSection);

        var glassSection = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        glassSection.Children.Add(new TextBlock { Text = "液态玻璃强度", VerticalAlignment = VerticalAlignment.Center });
        var glassCombo = new ComboBox { ItemsSource = new[] { "完整", "适中", "轻量" }, SelectedIndex = Math.Clamp(_settings.Data.GlassStrength, 0, 2), MinWidth = 120 };
        glassCombo.SelectionChanged += (_, _) =>
        {
            if (glassCombo.SelectedIndex < 0) return;
            _settings.Data.GlassStrength = glassCombo.SelectedIndex;
            _settings.Save();
            foreach (var card in root.Children.OfType<Border>()) UpdateGlassCard(card);
            _status.Text = "液态玻璃强度已更新，当前页面面板样式已同步刷新。";
        };
        glassSection.Children.Add(glassCombo);
        root.Children.Add(glassSection);

        root.Children.Add(new TextBlock { Text = "壁纸列表（按大学分类）", FontSize = 18, FontWeight = FontWeight.SemiBold });
        root.Children.Add(new TextBlock
        {
            Text = "列表显示每张壁纸的大学分类、分辨率及预处理主体素材状态。主体素材由资源工作流生成；本地不再执行模型推理。",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.72
        });
        var libraryActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var reloadLibrary = new Button { Content = "刷新壁纸列表" };
        var generateMissing = new Button { Content = "刷新素材状态" };
        reloadLibrary.Click += (_, _) => RenderWallpaperLibrary();
        generateMissing.Click += async (_, _) => await GenerateMissingProfilesAsync(generateMissing);
        libraryActions.Children.Add(reloadLibrary); libraryActions.Children.Add(generateMissing);
        root.Children.Add(libraryActions);
        root.Children.Add(_profileProgress);
        root.Children.Add(_profileProgressText);
        root.Children.Add(_wallpaperLibrary);
        RenderWallpaperLibrary();

        root.Children.Add(new TextBlock { Text = "图片来源管理", FontSize = 18, FontWeight = FontWeight.SemiBold });
        root.Children.Add(new TextBlock
        {
            Text = "自定义来源按列表顺序依次尝试；单个来源失败会自动跳过。网页模式只接受图片元素自身的 data-license 与 data-author/data-artist 元数据，不把网页级许可声明套用到所有图片；RSS/Atom 读取媒体附件，JSON API 可配置图片、标题、许可、许可链接、作者和来源页面字段。自定义第三方来源仍必须提供可识别的 CC BY、CC BY-SA、CC0 或公有领域许可；另有独立的高校官网/省级招考平台本机个人使用来源开关。官方来源仅用于本机非商业壁纸，不上传、不再分发，页面明确禁止下载/转载时跳过，并保存来源页面与署名说明。国际来源默认关闭，可在上方单独启用。",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.72
        });

        var addGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,120,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto") , ColumnSpacing = 8, RowSpacing = 8 };
        var name = new TextBox { Watermark = "来源名称" };
        var endpoint = new TextBox { Watermark = "https://…（可使用 {query} 占位符）" };
        var kind = new ComboBox { ItemsSource = new[] { "website", "feed", "json" }, SelectedIndex = 0 };
        var add = new Button { Content = "添加来源" };
        Grid.SetColumn(name, 0); Grid.SetColumn(endpoint, 1); Grid.SetColumn(kind, 2); Grid.SetColumn(add, 3);
        addGrid.Children.Add(name); addGrid.Children.Add(endpoint); addGrid.Children.Add(kind); addGrid.Children.Add(add);
        var mapping = new TextBox { Watermark = "JSON 字段路径：图片=image；标题=title；许可=license；许可链接=licenseUrl；作者=author；页面=url", Text = "image|title|license|author|url|licenseUrl" };
        Grid.SetRow(mapping, 1); Grid.SetColumnSpan(mapping, 4); addGrid.Children.Add(mapping);
        root.Children.Add(addGrid);

        _sourceList = new StackPanel { Spacing = 8 };
        root.Children.Add(_sourceList);
        add.Click += (_, _) =>
        {
            if (!Uri.TryCreate(endpoint.Text?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(name.Text))
            {
                _status.Text = "请填写来源名称和有效的 HTTP/HTTPS 地址。";
                return;
            }
            var fields = (mapping.Text ?? "image|title|license|author|url|licenseUrl").Split('|');
            var source = new SourceDefinition
            {
                Name = name.Text.Trim(), Endpoint = endpoint.Text.Trim(), Kind = kind.SelectedItem?.ToString() ?? "website",
                Order = _settings.Data.Sources.Count, Enabled = true,
                ImageUrlPath = fields.ElementAtOrDefault(0) ?? "image", TitlePath = fields.ElementAtOrDefault(1) ?? "title",
                LicensePath = fields.ElementAtOrDefault(2) ?? "license", ArtistPath = fields.ElementAtOrDefault(3) ?? "author",
                SourcePagePath = fields.ElementAtOrDefault(4) ?? "url", LicenseUrlPath = fields.ElementAtOrDefault(5) ?? "licenseUrl"
            };
            _settings.Data.Sources.Add(source); _settings.Save(); RenderSources();
            name.Text = ""; endpoint.Text = ""; _status.Text = "来源已添加并保存。";
        };
        RenderSources();

        var resourceDescription = new TextBlock
        {
            Text = _settings.Data.InitialResourcePullCompleted
                ? "资源已完成首次拉取。此后插件会按刷新间隔在后台静默更新壁纸与配套介绍；只有完整生成并保存新版本后才会切换，失败时保留当前可用版本。"
                : "首次使用请手动拉取一次壁纸与介绍文字。完成后，插件才会按刷新间隔在后台静默更新资源；首次拉取前不会擅自联网获取校园图片。",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.72
        };
        root.Children.Add(resourceDescription);
        var fullIntroText = new TextBlock
        {
            Text = _campusContent.GetActiveFullDescription() ?? "当前壁纸尚未保存完整高校介绍。",
            TextWrapping = TextWrapping.Wrap
        };
        root.Children.Add(new Expander
        {
            Header = "查看当前高校完整介绍",
            Content = new ScrollViewer { Content = fullIntroText, MaxHeight = 220 },
            IsExpanded = false
        });
        var lastSuccess = new TextBlock
        {
            Text = _settings.Data.LastContentRefreshUtc is DateTime last
                ? $"最近成功拉取：{last.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
                : "最近成功拉取：暂无记录",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.72
        };
        var pullResult = new TextBlock
        {
            Text = "手动拉取结果将在此处显示，包括高校资料、图片、介绍/署名、缓存及应用状态。",
            TextWrapping = TextWrapping.Wrap
        };
        var refresh = new Button
        {
            Content = _settings.Data.InitialResourcePullCompleted ? "立即手动更新壁纸与介绍" : "首次手动拉取壁纸与介绍",
            HorizontalAlignment = HorizontalAlignment.Left
        };
        refresh.Click += async (_, _) =>
        {
            refresh.IsEnabled = false;
            _status.Text = "正在获取高校目录、校园图片、介绍文字及来源许可信息…";
            pullResult.Text = "正在拉取。完成前不会替换当前可用壁纸。";
            try
            {
                var ok = await _service.RefreshContentAsync(userInitiated: true);
                var report = _service.LastRefreshReport;
                if (ok)
                {
                    var applyText = _service.LastRefreshWasApplied switch
                    {
                        true => "已应用：新校园壁纸已完成动画切换。",
                        false => "未能确认应用：资源已缓存，但壁纸切换未成功；请检查当前桌面壁纸与日志，必要时重试恢复原壁纸。",
                        null => "仅缓存：资源已保存，但当前课程状态/全局开关不允许切换；将在允许展示时使用。"
                    };
                    pullResult.Text =
                        $"结果：成功\n" +
                        $"高校：{report.UniversityName ?? "未记录"}\n" +
                        $"所在地：{report.UniversityLocation ?? "未提供"}\n" +
                        $"简介：{report.UniversityDescription ?? "未提供"}\n" +
                        $"图片：{report.ImageTitle ?? "已生成壁纸图片"}\n" +
                        $"来源页面：{report.ImageSource ?? "未提供"}\n" +
                        $"许可：{report.License ?? "未提供"}\n" +
                        $"作者：{report.Artist ?? "未提供"}\n" +
                        $"署名信息：{report.Credit ?? "未提供"}\n" +
                        $"是否要求署名：{(report.AttributionRequired ? "是" : "否/来源未标明")}\n" +
                        $"介绍元数据：{(report.MetadataSaved ? "已保存" : "未确认")}\n" +
                        $"资源缓存：已保存完整壁纸与配套介绍\n" +
                        $"来源诊断：\n{(report.SourceDiagnostics.Count == 0 ? "无额外诊断" : string.Join("\n", report.SourceDiagnostics.TakeLast(8)))}\n" +
                        applyText;
                    fullIntroText.Text = string.IsNullOrWhiteSpace(report.UniversityFullDescription) ? "本次资料源未提供完整介绍。" : report.UniversityFullDescription;
                    _status.Text = "拉取成功。壁纸图片、精简简介和完整介绍已分别保存。";
                    resourceDescription.Text = "资源已完成首次拉取。此后插件会按刷新间隔在后台静默更新壁纸与配套介绍；只有完整生成并保存新版本后才会切换，失败时保留当前可用版本。";
                    refresh.Content = "立即手动更新壁纸与介绍";
                    lastSuccess.Text = $"最近成功拉取：{DateTime.Now:yyyy-MM-dd HH:mm:ss}";
                }
                else
                {
                    var cacheText = _service.HasUsableCachedWallpaper
                        ? "旧版本仍可用，已保留；当前壁纸不会被本次失败操作替换。"
                        : "当前没有可用的旧版校园壁纸缓存。";
                    pullResult.Text =
                        $"结果：失败\n" +
                        $"原因：{report.FailureReason ?? "未找到满足要求的完整资源。"}\n" +
                        "可能原因：网络/来源不可达、来源未返回图片、图片分辨率不足、许可信息不完整或图片筛选未通过。\n" +
                        $"高校目录：{report.UniversityCount} 所\n" +
                        $"已尝试高校：{report.UniversitiesTried} 所\n" +
                        $"通过许可/标题初筛的图片候选：{report.ImagesFound} 项\n" +
                        $"图片下载/分辨率校验失败：{report.ImageDownloadFailures} 次\n" +
                        $"图片处理失败：{report.ImageProcessingFailures} 次\n" +
                        $"来源诊断：\n{(report.SourceDiagnostics.Count == 0 ? "无额外诊断" : string.Join("\n", report.SourceDiagnostics.TakeLast(12)))}\n" +
                        cacheText;
                    _status.Text = "拉取失败。首次拉取尚未完成，后台静默更新不会因此启用。";
                }
            }
            catch (Exception ex)
            {
                pullResult.Text = $"结果：异常\n原因：{ex.GetType().Name}: {ex.Message}\n" +
                    (_service.HasUsableCachedWallpaper ? "旧版缓存仍保留。" : "暂无可用旧版校园壁纸缓存。");
                _status.Text = "资源拉取过程中发生异常；请检查 ClassIsland 日志。";
            }
            finally { refresh.IsEnabled = true; }
        };
        root.Children.Add(refresh);
        root.Children.Add(pullResult);
        root.Children.Add(lastSuccess);
        var pageChildren = root.Children.ToList();
        root.Children.Clear();
        for (var index = 0; index < pageChildren.Count; index++)
        {
            var child = pageChildren[index];
            if (index >= 2 && child is StackPanel or Canvas)
                root.Children.Add(CreateGlassCard(child));
            else
                root.Children.Add(child);
        }
        Content = new ScrollViewer { Content = root };
    }


    private Border CreateGlassCard(Control child)
    {
        var border = new Border
        {
            Child = child,
            Padding = new Thickness(14),
            Margin = new Thickness(0, 3),
            BorderThickness = new Thickness(1)
        };
        UpdateGlassCard(border);
        return border;
    }

    private void UpdateGlassCard(Border border)
    {
        var strength = Math.Clamp(_settings.Data.GlassStrength, 0, 2);
        var alpha = strength switch { 0 => (byte)105, 2 => (byte)190, _ => (byte)150 };
        var borderAlpha = strength switch { 0 => (byte)165, 2 => (byte)65, _ => (byte)115 };
        var radius = strength switch { 0 => 24, 2 => 14, _ => 19 };
        border.CornerRadius = new CornerRadius(radius);
        border.BorderBrush = new SolidColorBrush(Color.FromArgb(borderAlpha, 235, 244, 255));
        border.Background = new SolidColorBrush(Color.FromArgb(alpha, 37, 54, 76));
    }

    private IEnumerable<string> EnumerateWallpaperFiles()
    {
        var folder = Path.Combine(_settings.ConfigFolder, "Wallpapers");
        if (!Directory.Exists(folder)) return Array.Empty<string>();
        return Directory.EnumerateFiles(folder)
            .Where(path => Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".bmp")
            .Where(path => !Path.GetFileName(path).StartsWith("transition-", StringComparison.OrdinalIgnoreCase))
            .Where(path => !Path.GetFileName(path).Contains(".subject.", StringComparison.OrdinalIgnoreCase) && !Path.GetFileName(path).Contains(".mask.", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private sealed record WallpaperRow(string Path, string University, string Category, string Title, int Width, int Height, bool HasProfile);

    private WallpaperRow ReadWallpaperRow(string path)
    {
        var university = "未分类高校";
        var category = "其它高校";
        var title = Path.GetFileNameWithoutExtension(path);
        try
        {
            var metadataPath = Path.ChangeExtension(path, ".source.json");
            if (File.Exists(metadataPath))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(metadataPath));
                var root = doc.RootElement;
                if (root.TryGetProperty("Name", out var name) && name.ValueKind == System.Text.Json.JsonValueKind.String)
                    university = name.GetString() ?? university;
                if (root.TryGetProperty("Title", out var imageTitle) && imageTitle.ValueKind == System.Text.Json.JsonValueKind.String)
                    title = imageTitle.GetString() ?? title;
                if (root.TryGetProperty("Projects", out var projects) && projects.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    var value = projects.GetString() ?? "";
                    category = value.Contains("985", StringComparison.OrdinalIgnoreCase) ? "985高校"
                        : value.Contains("211", StringComparison.OrdinalIgnoreCase) ? "211高校" : "其它高校";
                }
            }
        }
        catch { university = "元数据损坏 / 未分类高校"; }
        var decoder = BitmapDecoder.Create(new Uri(Path.GetFullPath(path)), BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        var frame = decoder.Frames[0];
        return new WallpaperRow(path, university, category, title, frame.PixelWidth, frame.PixelHeight, _transitions.HasValidWallpaperProfile(path));
    }

    private void RenderWallpaperLibrary()
    {
        _wallpaperLibrary.Children.Clear();
        var rows = new List<WallpaperRow>();
        foreach (var path in EnumerateWallpaperFiles())
        {
            try { rows.Add(ReadWallpaperRow(path)); }
            catch (Exception ex)
            {
                _wallpaperLibrary.Children.Add(new TextBlock { Text = $"无法读取壁纸：{Path.GetFileName(path)}（{ex.Message}）", TextWrapping = TextWrapping.Wrap });
            }
        }
        if (rows.Count == 0)
        {
            _wallpaperLibrary.Children.Add(new TextBlock { Text = "暂无已缓存壁纸。请先完成一次手动拉取。", Opacity = 0.7 });
            return;
        }

        foreach (var category in new[] { "985高校", "211高校", "其它高校" })
        {
            var categoryRows = rows.Where(x => x.Category == category).ToList();
            if (categoryRows.Count == 0) continue;
            _wallpaperLibrary.Children.Add(new TextBlock { Text = $"{category}（{categoryRows.Count} 张）", FontSize = 16, FontWeight = FontWeight.SemiBold });
            foreach (var school in categoryRows.GroupBy(x => x.University).OrderBy(x => x.Key, StringComparer.CurrentCulture))
            {
                _wallpaperLibrary.Children.Add(new TextBlock { Text = $"{school.Key}（{school.Count()} 张）", FontWeight = FontWeight.SemiBold, Margin = new Thickness(8, 4, 0, 0) });
                foreach (var item in school)
                {
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    var details = new TextBlock
                    {
                        Text = $"{item.Title}  |  {item.Width}×{item.Height}  |  主体配置：{(item.HasProfile ? "有效" : "缺失/无效")}",
                        VerticalAlignment = VerticalAlignment.Center,
                        TextWrapping = TextWrapping.Wrap
                    };
                    var regenerate = new Button { Content = "检查素材", MinWidth = 90 };
                    regenerate.Click += async (_, _) => await GenerateSingleProfileAsync(item, regenerate);
                    row.Children.Add(details); row.Children.Add(regenerate);
                    _wallpaperLibrary.Children.Add(row);
                }
            }
        }
    }

    private async Task GenerateSingleProfileAsync(WallpaperRow item, Button button)
    {
        button.IsEnabled = false;
        _profileProgress.Value = 0;
        _profileProgressText.Text = $"检查预处理素材：{item.University} / {item.Title}";
        try
        {
            var progress = new Progress<string>(message => _profileProgressText.Text = $"{item.University} / {item.Title}：{message}");
            var result = await _transitions.PrepareWallpaperProfileAsync(item.Path, force: false, progress: progress);
            _profileProgress.Value = 1;
            _profileProgressText.Text = $"{item.University} / {item.Title}：{result}";
            RenderWallpaperLibrary();
        }
        catch (Exception ex)
        {
            _profileProgressText.Text = $"{item.University} / {item.Title}：生成失败：{ex.GetType().Name}: {ex.Message}";
        }
        finally { button.IsEnabled = true; }
    }

    private Task GenerateMissingProfilesAsync(Button button)
    {
        button.IsEnabled = false;
        try
        {
            RenderWallpaperLibrary();
            _profileProgress.Value = 1;
            _profileProgressText.Text = "主体素材状态已刷新。缺失的主体 PNG 由 GitHub Actions 资源处理工作流生成；插件端不再执行本地推理。";
        }
        finally { button.IsEnabled = true; }
        return Task.CompletedTask;
    }

    private void RenderSources()
    {
        _sourceList.Children.Clear();
        foreach (var source in _settings.Data.Sources.Where(x => !x.IsBuiltIn).OrderBy(x => x.Order).ToList())
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var enabled = new CheckBox { Content = source.Name + "（" + source.Kind + "）", IsChecked = source.Enabled, VerticalAlignment = VerticalAlignment.Center };
            enabled.IsCheckedChanged += (_, _) => { source.Enabled = enabled.IsChecked ?? false; _settings.Save(); };
            var up = new Button { Content = "上移" }; var down = new Button { Content = "下移" }; var remove = new Button { Content = "删除" };
            up.Click += (_, _) => Move(source, -1); down.Click += (_, _) => Move(source, 1);
            remove.Click += (_, _) => { _settings.Data.Sources.Remove(source); NormalizeOrder(); _settings.Save(); RenderSources(); };
            row.Children.Add(enabled); row.Children.Add(up); row.Children.Add(down); row.Children.Add(remove);
            _sourceList.Children.Add(row);
        }
    }

    private async Task<bool> ShowSpecialResourceDisclaimerAsync()
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return false;

        var dialog = new Window
        {
            Title = "特殊图片来源免责声明",
            Width = 560,
            Height = 360,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var content = new StackPanel { Margin = new Thickness(22), Spacing = 14 };
        content.Children.Add(new TextBlock
        {
            Text = "特殊来源图片可能未明确标注公开再分发许可，或仅允许非商业使用。启用后，插件将下载特殊资源索引，并尝试从原始网站获取图片，仅供个人本地壁纸使用。用户应自行确认图片来源及使用权限；本功能不代表图片已获得再分发授权。明确禁止下载或使用的图片仍会被跳过。",
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(new TextBlock
        {
            Text = "未获授权的图片不会被复制到公开资源包。启用此功能不代表取得图片权利人的授权。",
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeight.SemiBold
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10 };
        var cancel = new Button { Content = "不同意", MinWidth = 100 };
        var agree = new Button { Content = "同意并继续", MinWidth = 120 };
        cancel.Click += (_, _) => dialog.Close(false);
        agree.Click += (_, _) => dialog.Close(true);
        actions.Children.Add(cancel);
        actions.Children.Add(agree);
        content.Children.Add(actions);
        dialog.Content = content;
        return await dialog.ShowDialog<bool>(owner);
    }

    private void Move(SourceDefinition source, int delta)
    {
        var ordered = _settings.Data.Sources.Where(x => !x.IsBuiltIn).OrderBy(x => x.Order).ToList();
        var index = ordered.IndexOf(source); var target = index + delta;
        if (index < 0 || target < 0 || target >= ordered.Count) return;
        (ordered[index], ordered[target]) = (ordered[target], ordered[index]);
        for (var i = 0; i < ordered.Count; i++) ordered[i].Order = i;
        _settings.Save(); RenderSources();
    }

    private void NormalizeOrder()
    {
        var ordered = _settings.Data.Sources.Where(x => !x.IsBuiltIn).OrderBy(x => x.Order).ToList();
        for (var i = 0; i < ordered.Count; i++) ordered[i].Order = i;
    }
}
