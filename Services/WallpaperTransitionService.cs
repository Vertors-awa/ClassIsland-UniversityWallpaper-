using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ClassIsland.UniversityWallpaper.Services;

/// <summary>
/// Desktop wallpaper-only transition. No topmost window is created, so desktop icons,
/// taskbar, shell input and mouse interaction remain owned by Explorer.
/// </summary>
public sealed class WallpaperTransitionService
{
    private const int DurationMs = 1200;
    private const int FrameCount = 24;
    private const long ModelMaxBytes = 20 * 1024 * 1024;
    private const string ModelSha256 = "309c8469258dda742793dce0ebea8e6dd393174f89934733ecc8b14c76f4ddd8";
    // Mainland-first order: community mirror, official rembg GitHub release, then the HF Hub.
    // Every candidate is independently downloaded and must match the exact pinned SHA-256.
    private static readonly string[] ModelUrls =
    {
        "https://hf-mirror.com/edgetools/u2netp/resolve/main/u2netp.onnx",
        "https://github.com/danielgatis/rembg/releases/download/v0.0.0/u2netp.onnx",
        "https://huggingface.co/edgetools/u2netp/resolve/main/u2netp.onnx"
    };
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };
    private readonly string _modelPath;
    private readonly string _frameFolder;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _modelGate = new();
    private Task? _modelWarmup;

    public WallpaperTransitionService(PluginOptions options, ILogger<WallpaperTransitionService> logger)
    {
        _modelPath = Path.Combine(options.ConfigFolder, "Models", "u2netp.onnx");
        _frameFolder = Path.Combine(options.ConfigFolder, "Transitions");
        _logger = logger;
        Directory.CreateDirectory(Path.GetDirectoryName(_modelPath)!);
        Directory.CreateDirectory(_frameFolder);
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
            StartModelWarmup();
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
            var useLayered = false;

            try
            {
                var segmentationSource = reverse ? current : target;
                var mask = CreateSubjectMask(segmentationSource, reverse ? currentPath : targetPath);
                foreground = CreateForeground(segmentationSource, mask);
                blurred = CreateBlurred(segmentationSource);
                useLayered = true;
                _logger.LogInformation("U²-NetP 主体分割完成，使用分层壁纸过渡。");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "主体分割不可用；本次切换退回普通平滑淡化。");
            }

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
                        foregroundOpacity = t <= phase ? 0 : Ease((t - phase) / (1 - phase));
                        frame = Compose(current, blurred, foreground, backgroundProgress, foregroundOpacity);
                    }
                    else
                    {
                        backgroundProgress = Ease(Math.Min(1, t / phase));
                        foregroundOpacity = t <= phase ? 1 : 1 - Ease((t - phase) / (1 - phase));
                        frame = Compose(blurred, target, foreground, backgroundProgress, foregroundOpacity);
                    }
                }
                else
                {
                    frame = Compose(current, target, null, eased, 0);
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
        if (wallpaper.ApplyTransitionFrame(targetPath)) return true;
        if (!reverse)
        {
            var restored = wallpaper.Restore();
            _logger.LogWarning("目标壁纸应用失败；已尝试恢复原壁纸，恢复结果：{Restored}", restored);
        }
        // Reverse transitions are recovered by LessonWallpaperService, which also
        // updates its state after the direct restore succeeds.
        return false;
    }

    private float[] CreateSubjectMask(BitmapSource source, string wallpaperPath)
    {
        Task? warmup;
        lock (_modelGate) warmup = _modelWarmup;
        if (warmup is null || !warmup.IsCompleted || !File.Exists(_modelPath))
            throw new InvalidOperationException("主体分割模型尚未完成下载与完整性校验，本次使用普通淡化。");
        using var sessionOptions = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2))
        };
        using var session = new InferenceSession(_modelPath, sessionOptions);

        var small = Resize(source, 320, 320);
        var converted = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[320 * 320 * 4];
        converted.CopyPixels(pixels, 320 * 4, 0);
        var tensor = new DenseTensor<float>(new[] { 1, 3, 320, 320 });
        float[] mean = { 0.485f, 0.456f, 0.406f };
        float[] std = { 0.229f, 0.224f, 0.225f };
        for (var y = 0; y < 320; y++)
        for (var x = 0; x < 320; x++)
        {
            var p = (y * 320 + x) * 4;
            var r = pixels[p + 2] / 255f;
            var g = pixels[p + 1] / 255f;
            var b = pixels[p] / 255f;
            tensor[0, 0, y, x] = (r - mean[0]) / std[0];
            tensor[0, 1, y, x] = (g - mean[1]) / std[1];
            tensor[0, 2, y, x] = (b - mean[2]) / std[2];
        }

        var inputName = session.InputMetadata.Keys.First();
        using var results = session.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) });
        var output = results.First().AsTensor<float>().ToArray();
        if (output.Length < 320 * 320) throw new InvalidDataException("U²-NetP 输出尺寸无效。");
        var min = output.Take(320 * 320).Min();
        var max = output.Take(320 * 320).Max();
        if (max - min < 0.0001f) throw new InvalidDataException("U²-NetP 未产生有效主体蒙版。");
        var mask = new float[320 * 320];
        for (var i = 0; i < mask.Length; i++)
        {
            var value = Math.Clamp((output[i] - min) / (max - min), 0, 1);
            // Suppress low-confidence haze and soften the matte edge.
            value = Math.Clamp((value - 0.08f) / 0.84f, 0, 1);
            mask[i] = value * value * (3 - 2 * value);
        }
        ApplyDescriptionOverlayMask(mask, wallpaperPath);
        return mask;
    }

    private static void ApplyDescriptionOverlayMask(float[] mask, string wallpaperPath)
    {
        // Description and attribution are baked into the wallpaper. Keep their full panel
        // in the foreground matte so the text never appears blurred, doubled or detached
        // from its matching campus image during the staged transition.
        try
        {
            var metadataPath = Path.ChangeExtension(wallpaperPath, ".source.json");
            if (!File.Exists(metadataPath)) return;
            using var document = JsonDocument.Parse(File.ReadAllText(metadataPath));
            if (!document.RootElement.TryGetProperty("Layout", out var layoutValue) ||
                !layoutValue.TryGetInt32(out var layout)) return;

            var (left, top, right, bottom) = layout switch
            {
                0 => (12, 195, 199, 297),
                1 => (221, 0, 320, 320),
                2 => (0, 225, 320, 320),
                3 => (196, 0, 320, 320),
                _ => (0, 320, 0, 320)
            };
            if (right > left && bottom > top)
            {
                for (var y = Math.Max(0, top); y < Math.Min(320, bottom); y++)
                for (var x = Math.Max(0, left); x < Math.Min(320, right); x++)
                    mask[y * 320 + x] = 1;
            }

            // The image credit/license footer is also part of the same visual resource.
            for (var y = 307; y < 320; y++)
            for (var x = 0; x < 320; x++)
                mask[y * 320 + x] = 1;
        }
        catch
        {
            // Missing or malformed metadata must not prevent a normal transition.
        }
    }

    private void StartModelWarmup()
    {
        lock (_modelGate)
        {
            if (_modelWarmup is null || (_modelWarmup.IsCompleted && !File.Exists(_modelPath)))
            {
                _modelWarmup = Task.Run(() =>
                {
                    try { EnsureModel(); }
                    catch (Exception ex) { _logger.LogWarning(ex, "U²-NetP 模型下载或校验失败；本次使用普通平滑淡化。"); }
                });
            }
        }
    }

    private void EnsureModel()
    {
        if (File.Exists(_modelPath))
        {
            var existing = new FileInfo(_modelPath);
            if (existing.Length <= ModelMaxBytes &&
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_modelPath))).Equals(ModelSha256, StringComparison.OrdinalIgnoreCase))
                return;
            File.Delete(_modelPath);
        }

        var failures = new List<string>();
        foreach (var url in ModelUrls)
        {
            var temp = _modelPath + ".download";
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
                using var response = Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is long length && (length <= 0 || length > ModelMaxBytes))
                    throw new InvalidDataException("主体分割模型大小超出限制。");
                using (var input = response.Content.ReadAsStream())
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    long total = 0;
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        total += read;
                        if (total > ModelMaxBytes) throw new InvalidDataException("主体分割模型超过20 MiB限制。");
                        output.Write(buffer, 0, read);
                    }
                    output.Flush(true);
                }

                var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(temp)));
                if (!hash.Equals(ModelSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("模型 SHA-256 不匹配；该下载源未提供预期的官方模型文件。");
                File.Move(temp, _modelPath, true);
                _logger.LogInformation("U²-NetP 模型已从可用来源下载并通过 SHA-256 校验：{Host}", new Uri(url).Host);
                return;
            }
            catch (Exception ex)
            {
                failures.Add($"{new Uri(url).Host}: {ex.GetType().Name}: {ex.Message}");
                _logger.LogWarning(ex, "U²-NetP 模型来源不可用或校验失败，继续尝试下一来源：{Host}", new Uri(url).Host);
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }
        throw new AggregateException("所有 U²-NetP 模型下载来源均失败：" + string.Join(" | ", failures));
    }

    private static BitmapSource CreateForeground(BitmapSource source, float[] mask)
    {
        var width = source.PixelWidth; var height = source.PixelHeight;
        var bgra = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[width * height * 4];
        bgra.CopyPixels(pixels, width * 4, 0);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var fx = Math.Clamp((x + 0.5) * 320 / width - 0.5, 0, 319);
            var fy = Math.Clamp((y + 0.5) * 320 / height - 0.5, 0, 319);
            var x0 = (int)fx; var y0 = (int)fy;
            var x1 = Math.Min(319, x0 + 1); var y1 = Math.Min(319, y0 + 1);
            var tx = (float)(fx - x0); var ty = (float)(fy - y0);
            var top = mask[y0 * 320 + x0] * (1 - tx) + mask[y0 * 320 + x1] * tx;
            var bottom = mask[y1 * 320 + x0] * (1 - tx) + mask[y1 * 320 + x1] * tx;
            var alpha = top * (1 - ty) + bottom * ty;
            pixels[(y * width + x) * 4 + 3] = (byte)(Math.Clamp(alpha, 0, 1) * 255);
        }
        var result = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        result.Freeze();
        return result;
    }

    private static BitmapSource CreateBlurred(BitmapSource source)
    {
        // A low-resolution round trip creates a deterministic, inexpensive soft-focus base.
        // It avoids a full-frame convolution and keeps the animation responsive on CPU-only PCs.
        var smallWidth = Math.Max(1, source.PixelWidth / 12);
        var smallHeight = Math.Max(1, source.PixelHeight / 12);
        return Resize(Resize(source, smallWidth, smallHeight), source.PixelWidth, source.PixelHeight);
    }

    private static BitmapSource Compose(BitmapSource from, BitmapSource to, BitmapSource? foreground, double backgroundProgress, double foregroundOpacity)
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
                dc.DrawImage(foreground, rect);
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
        return bitmap;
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
