using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;

namespace ClassIsland.UniversityWallpaper.Services;

/// <summary>
/// Desktop wallpaper-only transition. No topmost window is created, so desktop icons,
/// taskbar, shell input and mouse interaction remain owned by Explorer.
/// </summary>
public sealed class WallpaperTransitionService
{
    private const int DurationMs = 1200;
    private const int FrameCount = 24;
    private readonly string _frameFolder;
    private readonly string _finalFolder;
    private readonly ILogger _logger;
    private readonly PluginSettings _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WallpaperTransitionService(PluginOptions options, PluginSettings settings, ILogger<WallpaperTransitionService> logger)
    {
        _frameFolder = Path.Combine(options.ConfigFolder, "Transitions");
        _finalFolder = Path.Combine(options.ConfigFolder, "RenderedWallpapers");
        _logger = logger;
        _settings = settings;
        Directory.CreateDirectory(_frameFolder);
        Directory.CreateDirectory(_finalFolder);
    }

    public Task<bool> ApplyCampusAsync(WallpaperController wallpaper, string targetPath) =>
        RunTransitionAsync(wallpaper, targetPath, reverse: false);

    public Task<bool> RestoreOriginalAsync(WallpaperController wallpaper, string originalPath) =>
        RunTransitionAsync(wallpaper, originalPath, reverse: true);

    private async Task<bool> RunTransitionAsync(WallpaperController wallpaper, string targetPath, bool reverse)
    {
        if (!File.Exists(targetPath)) return false;
        await _gate.WaitAsync().ConfigureAwait(false);
        var preparedForApply = reverse;
        try
        {
            if (!reverse) { wallpaper.PrepareForTransition(); preparedForApply = true; }
            var current = wallpaper.GetCurrentWallpaperPath();
            if (string.IsNullOrWhiteSpace(current) || !File.Exists(current))
                return ApplyTargetOrRestore(wallpaper, targetPath, reverse);

            return await RunStaAsync(() => AnimateCore(wallpaper, current, targetPath, reverse)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "壁纸动画失败，将直接应用目标壁纸（仅在原壁纸备份已成功建立后）。");
            if (preparedForApply && wallpaper.ApplyTransitionFrame(targetPath)) return true;
            if (preparedForApply && !reverse)
            {
                var restored = wallpaper.Restore();
                _logger.LogWarning("动画失败且目标壁纸无法应用；已尝试恢复原壁纸，恢复结果：{Restored}", restored);
            }
            return false;
        }
        finally { _gate.Release(); }
    }

    private bool AnimateCore(WallpaperController wallpaper, string currentPath, string targetPath, bool reverse)
    {
        var token = Guid.NewGuid().ToString("N");
        var frames = new List<string>();
        try
        {
            BitmapSource current = LoadBitmap(currentPath);
            BitmapSource target = LoadBitmap(targetPath);
            BitmapSource? foreground = null;
            BitmapSource? blurred = null;
            TransitionTextLayers? textLayers = null;
            TransitionTextLayers? previousTextLayers = null;
            var useLayered = false;

            if (_settings.Data.EnableSubjectProminence)
            {
                try
                {
                    var segmentationPath = reverse ? currentPath : targetPath;
                    var subjectPath = Path.Combine(Path.GetDirectoryName(segmentationPath)!,
                        Path.GetFileNameWithoutExtension(segmentationPath) + ".subject.png");
                    if (File.Exists(subjectPath))
                    {
                        foreground = LoadBitmap(subjectPath);
                        blurred = CreateBlurred(reverse ? current : target);
                        useLayered = true;
                        _logger.LogInformation("已加载 GitHub Actions 预处理的主体素材：{SubjectPath}", subjectPath);
                    }
                    else
                    {
                        _logger.LogInformation("未找到预处理主体素材；本次切换使用普通平滑淡化。");
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "预处理主体素材不可用；本次切换退回普通平滑淡化。");
                }
            }
            else
            {
                _logger.LogInformation("用户已关闭主体突出效果；本次切换使用普通平滑淡化。");
            }

            try { previousTextLayers = CreateTextLayers(currentPath); }
            catch (Exception ex) { _logger.LogWarning(ex, "无法创建旧壁纸文字淡出层；继续切换。"); }
            try { textLayers = CreateTextLayers(targetPath); }
            catch (Exception ex) { _logger.LogWarning(ex, "无法创建新壁纸文字淡入层；继续切换。"); }

            for (var i = 0; i < FrameCount; i++)
            {
                var t = (double)i / (FrameCount - 1);
                var eased = Ease(t);
                BitmapSource frame;
                if (useLayered && foreground is not null && blurred is not null)
                {
                    var phase = 0.68;
                    double backgroundProgress;
                    double foregroundOpacity;
                    if (!reverse)
                    {
                        backgroundProgress = Ease(Math.Min(1, t / phase));
                        var foregroundProgress = t <= phase ? 0 : Ease((t - phase) / (0.80 - phase));
                        foregroundOpacity = foregroundProgress;
                        var foregroundScale = 1.035 - 0.035 * foregroundProgress;
                        var panelOpacity = foregroundProgress;
                        var titleOpacity = Ease(Math.Clamp((t - 0.80) / 0.10, 0, 1));
                        var descriptionOpacity = Ease(Math.Clamp((t - 0.90) / 0.10, 0, 1));
                        var oldPanelOpacity = 1 - Ease(Math.Clamp((t - 0.42) / 0.16, 0, 1));
                        var oldTextOpacity = 1 - Ease(Math.Clamp((t - 0.50) / 0.16, 0, 1));
                        frame = Compose(current, blurred, foreground, backgroundProgress, foregroundOpacity, foregroundScale,
                            textLayers?.Panel, textLayers?.Title, textLayers?.Description,
                            panelOpacity, titleOpacity, descriptionOpacity,
                            previousTextLayers?.Panel, previousTextLayers?.Title, previousTextLayers?.Description,
                            oldPanelOpacity, oldTextOpacity, oldTextOpacity);
                    }
                    else
                    {
                        backgroundProgress = Ease(Math.Min(1, t / phase));
                        var foregroundProgress = t <= phase ? 0 : Ease((t - phase) / (0.80 - phase));
                        foregroundOpacity = 1 - foregroundProgress;
                        var foregroundScale = 1.0 + 0.035 * foregroundProgress;
                        var panelOpacity = foregroundProgress;
                        var titleOpacity = Ease(Math.Clamp((t - 0.80) / 0.10, 0, 1));
                        var descriptionOpacity = Ease(Math.Clamp((t - 0.90) / 0.10, 0, 1));
                        var oldPanelOpacity = 1 - Ease(Math.Clamp((t - 0.42) / 0.16, 0, 1));
                        var oldTextOpacity = 1 - Ease(Math.Clamp((t - 0.50) / 0.16, 0, 1));
                        frame = Compose(blurred, target, foreground, backgroundProgress, foregroundOpacity, foregroundScale,
                            textLayers?.Panel, textLayers?.Title, textLayers?.Description,
                            panelOpacity, titleOpacity, descriptionOpacity,
                            previousTextLayers?.Panel, previousTextLayers?.Title, previousTextLayers?.Description,
                            oldPanelOpacity, oldTextOpacity, oldTextOpacity);
                    }
                }
                else
                {
                    var panelProgress = Ease(Math.Clamp((t - 0.68) / 0.12, 0, 1));
                    var titleProgress = Ease(Math.Clamp((t - 0.80) / 0.10, 0, 1));
                    var descriptionProgress = Ease(Math.Clamp((t - 0.90) / 0.10, 0, 1));
                    var oldPanelOpacity = 1 - Ease(Math.Clamp((t - 0.42) / 0.16, 0, 1));
                    var oldTextOpacity = 1 - Ease(Math.Clamp((t - 0.50) / 0.16, 0, 1));
                    frame = Compose(current, target, null, eased, 0, 1,
                        textLayers?.Panel, textLayers?.Title, textLayers?.Description,
                        panelProgress, titleProgress, descriptionProgress,
                        previousTextLayers?.Panel, previousTextLayers?.Title, previousTextLayers?.Description,
                        oldPanelOpacity, oldTextOpacity, oldTextOpacity);
                }

                var path = Path.Combine(_frameFolder, $"transition-{token}-{i:D2}.jpg");
                SaveJpeg(frame, path);
                frames.Add(path);
            }

            var stopwatch = Stopwatch.StartNew();
            var frameInterval = DurationMs / FrameCount;
            for (var i = 0; i < frames.Count; i++)
            {
                if (!wallpaper.ApplyTransitionFrame(frames[i])) return ApplyTargetOrRestore(wallpaper, targetPath, reverse);
                var remaining = (i + 1) * frameInterval - (int)stopwatch.ElapsedMilliseconds;
                if (remaining > 0) Thread.Sleep(remaining);
            }
            return ApplyTargetOrRestore(wallpaper, targetPath, reverse);
        }
        finally
        {
            foreach (var frame in frames)
                try { if (File.Exists(frame)) File.Delete(frame); } catch { }
        }
    }

    private bool ApplyTargetOrRestore(WallpaperController wallpaper, string targetPath, bool reverse)
    {
        string finalPath = targetPath;
        try { finalPath = CreateFinalWallpaperPath(targetPath); }
        catch (Exception ex) { _logger.LogWarning(ex, "无法生成最终文字合成壁纸；尝试应用原始图片。"); }
        if (wallpaper.ApplyTransitionFrame(finalPath)) return true;
        if (!string.Equals(finalPath, targetPath, StringComparison.OrdinalIgnoreCase) &&
            wallpaper.ApplyTransitionFrame(targetPath)) return true;
        if (!reverse)
        {
            var restored = wallpaper.Restore();
            _logger.LogWarning("目标壁纸应用失败；已尝试恢复原壁纸，恢复结果：{Restored}", restored);
        }
        return false;
    }

    // Windows' desktop wallpaper API accepts one bitmap. Keep source photos and text
    // metadata separate, then flatten only the final rendered desktop output.
    private string CreateFinalWallpaperPath(string sourcePath)
    {
        var metadataPath = Path.ChangeExtension(sourcePath, ".source.json");
        var sourceHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(sourcePath)));
        var metadataHash = File.Exists(metadataPath)
            ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(metadataPath))) : "no-metadata";
        var subjectPath = Path.Combine(Path.GetDirectoryName(sourcePath) ?? "",
            Path.GetFileNameWithoutExtension(sourcePath) + ".subject.png");
        var subjectHash = File.Exists(subjectPath)
            ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(subjectPath))) : "no-subject";
        var settingKey = string.Join("|", "render-v3", _settings.Data.TextPositionLocked, _settings.Data.TextLayoutMode,
            _settings.Data.ManualTextPositionX.ToString("F4", System.Globalization.CultureInfo.InvariantCulture),
            _settings.Data.ManualTextPositionY.ToString("F4", System.Globalization.CultureInfo.InvariantCulture),
            _settings.Data.GlassStrength);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceHash + "|" + metadataHash + "|" + subjectHash + "|" + settingKey)))[..20].ToLowerInvariant();
        var output = Path.Combine(_finalFolder, Path.GetFileNameWithoutExtension(sourcePath) + "-" + key + ".jpg");
        if (File.Exists(output) && new FileInfo(output).Length > 0) return output;

        var source = LoadBitmap(sourcePath);
        var layers = CreateTextLayers(sourcePath);
        var final = Compose(source, source, null, 1, 0, 1,
            layers?.Panel, layers?.Title, layers?.Description, 1, 1, 1);
        SaveJpeg(final, output);
        try
        {
            foreach (var old in Directory.GetFiles(_finalFolder, "*.jpg")
                .OrderByDescending(File.GetLastWriteTimeUtc).Skip(80))
                try { File.Delete(old); } catch { }
        }
        catch { }
        return output;
    }

    public string GetModelStatus() =>
        "主体分割由 GitHub Actions 预处理；插件端不再下载模型或执行 ONNX 推理。缺少主体素材时自动使用普通平滑淡化。";

    public Task<string> PrepareWallpaperProfileAsync(string wallpaperPath, bool force = false, IProgress<string>? progress = null)
    {
        progress?.Report("正在检查预处理主体素材…");
        var subjectPath = Path.Combine(Path.GetDirectoryName(wallpaperPath) ?? "",
            Path.GetFileNameWithoutExtension(wallpaperPath) + ".subject.png");
        return Task.FromResult(File.Exists(subjectPath)
            ? "已找到 GitHub Actions 生成的主体素材。"
            : "尚无预处理主体素材；请等待资源处理工作流生成，当前壁纸仍可正常淡化切换。");
    }

    public bool HasValidWallpaperProfile(string wallpaperPath)
    {
        try
        {
            var subjectPath = Path.Combine(Path.GetDirectoryName(wallpaperPath) ?? "",
                Path.GetFileNameWithoutExtension(wallpaperPath) + ".subject.png");
            if (!File.Exists(subjectPath) || new FileInfo(subjectPath).Length == 0) return false;
            var decoder = BitmapDecoder.Create(new Uri(Path.GetFullPath(subjectPath)),
                BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            return decoder.Frames.Count > 0 && decoder.Frames[0].PixelWidth >= 320 &&
                decoder.Frames[0].PixelHeight >= 180;
        }
        catch { return false; }
    }

    private static BitmapSource CreateBlurred(BitmapSource source, int divisor = 12)
    {
        // A low-resolution round trip creates a deterministic, inexpensive soft-focus base.
        // It avoids a full-frame convolution and keeps the animation responsive on CPU-only PCs.
        var scale = Math.Clamp(divisor, 4, 24);
        var smallWidth = Math.Max(1, source.PixelWidth / scale);
        var smallHeight = Math.Max(1, source.PixelHeight / scale);
        return Resize(Resize(source, smallWidth, smallHeight), source.PixelWidth, source.PixelHeight);
    }

    private TransitionTextLayers? CreateTextLayers(string wallpaperPath)
    {
        var metadataPath = Path.ChangeExtension(wallpaperPath, ".source.json");
        if (!File.Exists(metadataPath)) return null;
        using var document = JsonDocument.Parse(File.ReadAllText(metadataPath));
        var root = document.RootElement;
        string Read(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
        var storedLayout = root.TryGetProperty("Layout", out var layoutValue) && layoutValue.TryGetInt32(out var parsedLayout)
            ? Math.Clamp(parsedLayout, 0, 3) : 2;
        var layout = _settings.Data.TextPositionLocked
            ? ResolveLockedLayout(storedLayout)
            : DetectAdaptiveLayout(wallpaperPath, storedLayout);

        var schoolName = Read("Name");
        var location = Read("Location");
        var description = Read("Description");
        var descriptionSource = Read("DescriptionSource");
        var officialSummary = Read("OfficialSummary");
        var imageResolutionScale = root.TryGetProperty("ImageResolutionScale", out var scaleValue) &&
            scaleValue.TryGetDouble(out var parsedScale) ? Math.Clamp(parsedScale, 0.72, 1.28) : 1.0;
        var projects = Read("Projects");
        var homepage = Read("OfficialHomepage");
        var imageTitle = Read("Title");
        var artist = Read("Artist");
        var license = Read("License");
        var sourcePage = Read("SourcePage");
        if (string.IsNullOrWhiteSpace(schoolName)) return null;

        var sections = new List<string>();
        if (!string.IsNullOrWhiteSpace(description))
            sections.Add((string.IsNullOrWhiteSpace(descriptionSource) ? "学校概况" : "学校概况（百度百科）") + "\n" + description.Trim());
        if (!string.IsNullOrWhiteSpace(officialSummary)) sections.Add("办学与发展\n" + officialSummary.Trim());
        if (!string.IsNullOrWhiteSpace(projects)) sections.Add("高校类别\n" + projects.Replace(",", " · "));
        if (!string.IsNullOrWhiteSpace(location)) sections.Add("所在地\n" + location.Trim());
        if (!string.IsNullOrWhiteSpace(homepage)) sections.Add("官方资料\n" + homepage);
        var introduction = string.Join("\n\n", sections);
        if (introduction.Length > 420) introduction = introduction[..420].TrimEnd() + "…";
        var credit = $"图片：{imageTitle}  ·  作者：{artist}  ·  许可：{license}  ·  来源：{sourcePage}";

        const int width = 1920, height = 1080;
        var panelRect = layout == 4
            ? new Rect(Math.Clamp(_settings.Data.ManualTextPositionX, 0, 0.57) * width,
                Math.Clamp(_settings.Data.ManualTextPositionY, 0, 0.66) * height, 820, 360)
            : layout switch
            {
                0 => new Rect(72, 72, 820, 360),
                1 => new Rect(1028, 72, 820, 360),
                2 => new Rect(72, 648, 820, 360),
                _ => new Rect(1028, 648, 820, 360)
            };
        var glassStrength = Math.Clamp(_settings.Data.GlassStrength, 0, 2);
        var blurDivisor = glassStrength switch { 0 => 18, 2 => 6, _ => 12 };
        var panelAlpha = glassStrength switch { 0 => (byte)125, 2 => (byte)200, _ => (byte)165 };
        var borderAlpha = glassStrength switch { 0 => (byte)185, 2 => (byte)70, _ => (byte)125 };
        var glassBackground = CreateBlurred(LoadBitmap(wallpaperPath), blurDivisor);
        var panel = RenderLayer(dc =>
        {
            dc.PushClip(new RectangleGeometry(panelRect, 28, 28));
            dc.DrawImage(glassBackground, new Rect(0, 0, width, height));
            dc.Pop();
            var brush = new SolidColorBrush(Color.FromArgb(panelAlpha, 12, 22, 38));
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(borderAlpha, 255, 255, 255)), 1.2);
            dc.DrawRoundedRectangle(brush, pen, panelRect, 28, 28);
        });
        var title = RenderLayer(dc =>
        {
            DrawOverlayText(dc, schoolName, 52, new Rect(panelRect.X + 38, panelRect.Y + 32, panelRect.Width - 76, 90), true);
        });
        var details = RenderLayer(dc =>
        {
            DrawOverlayText(dc, location, 26, new Rect(panelRect.X + 40, panelRect.Y + 135, panelRect.Width - 80, 42), false);
            DrawOverlayText(dc, introduction,
                AdaptiveFontSize(introduction, panelRect.Width - 80, 150, 19 * imageResolutionScale),
                new Rect(panelRect.X + 40, panelRect.Y + 190, panelRect.Width - 80, 145), false);
            DrawOverlayText(dc, credit, 12, new Rect(35, 1038, 1850, 28), false);
        });
        return new TransitionTextLayers(panel, title, details);
    }

    private int ResolveLockedLayout(int fallback)
    {
        return _settings.Data.TextLayoutMode switch
        {
            "top-left" => 0,
            "top-right" => 1,
            "bottom-left" => 2,
            "bottom-right" => 3,
            "manual" => 4,
            _ => fallback
        };
    }

    private static int DetectAdaptiveLayout(string wallpaperPath, int fallback)
    {
        try
        {
            var subjectPath = Path.Combine(Path.GetDirectoryName(wallpaperPath) ?? "",
                Path.GetFileNameWithoutExtension(wallpaperPath) + ".subject.png");
            if (!File.Exists(subjectPath)) return fallback;
            var source = LoadBitmap(subjectPath);
            var bgra = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            var width = bgra.PixelWidth; var height = bgra.PixelHeight;
            var pixels = new byte[width * height * 4];
            bgra.CopyPixels(pixels, width * 4, 0);
            var minX = width; var minY = height; var maxX = -1; var maxY = -1; var count = 0;
            for (var y = 0; y < height; y += 3)
            for (var x = 0; x < width; x += 3)
            {
                if (pixels[(y * width + x) * 4 + 3] < 72) continue;
                minX = Math.Min(minX, x); minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y); count++;
            }
            if (count < 20 || maxX < 0 || maxY < 0) return fallback;
            var centerX = (minX + maxX) / (2.0 * width);
            var centerY = (minY + maxY) / (2.0 * height);
            var textLeft = centerX >= 0.5;
            var textTop = centerY >= 0.5;
            return textTop ? (textLeft ? 0 : 1) : (textLeft ? 2 : 3);
        }
        catch { return fallback; }
    }

    private static BitmapSource RenderLayer(Action<DrawingContext> draw)
    {
        const int width = 1920, height = 1080;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) draw(dc);
        var result = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        result.Render(visual);
        result.Freeze();
        return result;
    }

    private static void DrawOverlayText(DrawingContext dc, string text, double size, Rect bounds, bool bold)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var formatted = new FormattedText(text, System.Globalization.CultureInfo.GetCultureInfo("zh-CN"),
            FlowDirection.LeftToRight, new Typeface(new FontFamily("Microsoft YaHei"), FontStyles.Normal,
                bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal), size, Brushes.White, 1.0);
        formatted.MaxTextWidth = bounds.Width;
        formatted.MaxTextHeight = bounds.Height;
        formatted.Trimming = TextTrimming.CharacterEllipsis;
        dc.DrawText(formatted, new Point(bounds.X, bounds.Y));
    }

    private static double AdaptiveFontSize(string text, double width, double height, double preferred)
    {
        var estimatedLines = Math.Max(1, text.Split('\n').Sum(line =>
            Math.Max(1, (int)Math.Ceiling(line.Length * preferred / Math.Max(1, width)))));
        var availableLines = Math.Max(1, height / (preferred * 1.45));
        var scale = Math.Min(1.0, Math.Sqrt(availableLines / estimatedLines));
        return Math.Clamp(preferred * scale, 13, preferred);
    }

    private sealed record TransitionTextLayers(BitmapSource Panel, BitmapSource Title, BitmapSource Description);

    private static BitmapSource Compose(BitmapSource from, BitmapSource to, BitmapSource? foreground,
        double backgroundProgress, double foregroundOpacity, double foregroundScale = 1.0,
        BitmapSource? textPanel = null, BitmapSource? titleLayer = null, BitmapSource? descriptionLayer = null,
        double panelOpacity = 0, double titleOpacity = 0, double descriptionOpacity = 0,
        BitmapSource? previousPanel = null, BitmapSource? previousTitle = null, BitmapSource? previousDescription = null,
        double previousPanelOpacity = 0, double previousTitleOpacity = 0, double previousDescriptionOpacity = 0)
    {
        const int width = 1920, height = 1080;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var rect = new Rect(0, 0, width, height);
            dc.DrawImage(from, rect);
            dc.PushOpacity(backgroundProgress);
            dc.DrawImage(to, rect);
            dc.Pop();
            if (foreground is not null && foregroundOpacity > 0)
            {
                dc.PushOpacity(foregroundOpacity);
                var scaledWidth = width * foregroundScale;
                var scaledHeight = height * foregroundScale;
                var foregroundRect = new Rect((width - scaledWidth) / 2, (height - scaledHeight) / 2, scaledWidth, scaledHeight);
                dc.DrawImage(foreground, foregroundRect);
                dc.Pop();
            }
            DrawTextLayer(previousPanel, previousPanelOpacity, 0);
            DrawTextLayer(previousTitle, previousTitleOpacity, -10 * (1 - previousTitleOpacity));
            DrawTextLayer(previousDescription, previousDescriptionOpacity, -10 * (1 - previousDescriptionOpacity));
            DrawTextLayer(textPanel, panelOpacity, 0);
            DrawTextLayer(titleLayer, titleOpacity, 14 * (1 - titleOpacity));
            DrawTextLayer(descriptionLayer, descriptionOpacity, 16 * (1 - descriptionOpacity));

            void DrawTextLayer(BitmapSource? layer, double opacity, double offsetY)
            {
                if (layer is null || opacity <= 0) return;
                dc.PushOpacity(Math.Clamp(opacity, 0, 1));
                dc.DrawImage(layer, new Rect(0, offsetY, width, height));
                dc.Pop();
            }
        }
        var result = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        result.Render(visual); result.Freeze();
        return result;
    }

    private static BitmapSource Resize(BitmapSource source, int width, int height)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) dc.DrawImage(source, new Rect(0, 0, width, height));
        var result = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        result.Render(visual); result.Freeze();
        return result;
    }

    private static BitmapSource LoadBitmap(string path)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit(); bitmap.UriSource = new Uri(path); bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache; bitmap.EndInit(); bitmap.Freeze();
        const double targetAspect = 16.0 / 9.0;
        var sourceAspect = bitmap.PixelWidth / (double)Math.Max(1, bitmap.PixelHeight);
        BitmapSource result = bitmap;
        if (sourceAspect > targetAspect)
        {
            var cropWidth = Math.Max(1, (int)Math.Round(bitmap.PixelHeight * targetAspect));
            var x = Math.Max(0, (bitmap.PixelWidth - cropWidth) / 2);
            result = new CroppedBitmap(bitmap, new Int32Rect(x, 0, cropWidth, bitmap.PixelHeight));
        }
        else if (sourceAspect < targetAspect)
        {
            var cropHeight = Math.Max(1, (int)Math.Round(bitmap.PixelWidth / targetAspect));
            var y = Math.Max(0, (bitmap.PixelHeight - cropHeight) / 2);
            result = new CroppedBitmap(bitmap, new Int32Rect(0, y, bitmap.PixelWidth, cropHeight));
        }
        if (result.CanFreeze) result.Freeze();
        return result;
    }

    private static void SaveJpeg(BitmapSource bitmap, string path)
    {
        var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static double Ease(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return 1 - Math.Pow(1 - t, 3);
    }

    private static Task<T> RunStaAsync<T>(Func<T> action)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.SetResult(action()); }
            catch (Exception ex) { completion.SetException(ex); }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }
}
