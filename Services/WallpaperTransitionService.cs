using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Compression;
using System.IO;
using System.Linq;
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
    private const string LegacyModelSha256 = "309c8469258dda742793dce0ebea8e6dd393174f89934733ecc8b14c76f4ddd8";
    private static readonly (string Url, string? Accept)[] ModelDownloadSources =
    {
        ("https://api.github.com/repos/Vertors-awa/ClassIsland-UniversityWallpaper-/contents/Data/Models/u2netp.onnx?ref=main", "application/vnd.github.raw+json"),
        ("https://cdn.jsdelivr.net/gh/Vertors-awa/ClassIsland-UniversityWallpaper-@main/Data/Models/u2netp.onnx", null),
        ("https://raw.githubusercontent.com/Vertors-awa/ClassIsland-UniversityWallpaper-/main/Data/Models/u2netp.onnx", null)
    };
    private readonly string _modelPath;
    private readonly string _modelStatePath;
    private readonly string _frameFolder;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _modelUpdateGate = new(1, 1);
    private readonly object _profileSync = new();
    private readonly string _profileFolder;
    private string _activeModelSha256 = LegacyModelSha256;

    public WallpaperTransitionService(PluginOptions options, ILogger<WallpaperTransitionService> logger)
    {
        _modelPath = Path.Combine(options.ConfigFolder, "Models", "u2netp.onnx");
        _modelStatePath = Path.Combine(options.ConfigFolder, "Models", "u2netp.manifest.json");
        _frameFolder = Path.Combine(options.ConfigFolder, "Transitions");
        _profileFolder = Path.Combine(options.ConfigFolder, "WallpaperProfiles");
        _logger = logger;
        Directory.CreateDirectory(Path.GetDirectoryName(_modelPath)!);
        Directory.CreateDirectory(_frameFolder);
        Directory.CreateDirectory(_profileFolder);
        LoadModelState();
        TryDeployBundledModel();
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
            var useLayered = false;

            try
            {
                var segmentationSource = reverse ? current : target;
                var segmentationPath = reverse ? currentPath : targetPath;
                var mask = LoadOrCreateSubjectMask(segmentationSource, segmentationPath, force: false);
                foreground = CreateForeground(segmentationSource, mask);
                blurred = CreateBlurred(segmentationSource);
                useLayered = true;
                _logger.LogInformation("U²-NetP 主体分割完成，使用分层壁纸过渡。");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "主体分割不可用；本次切换退回普通平滑淡化。");
            }

            try
            {
                textLayers = CreateTextLayers(reverse ? currentPath : targetPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "无法创建独立标题/介绍动画层；保留原壁纸文字并继续普通过渡。");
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
                        var foregroundProgress = t <= phase ? 0 : Ease((t - phase) / (1 - phase));
                        foregroundOpacity = foregroundProgress;
                        var foregroundScale = 1.035 - 0.035 * foregroundProgress;
                        var panelOpacity = foregroundProgress;
                        var titleOpacity = Ease(Math.Clamp((t - 0.80) / 0.10, 0, 1));
                        var descriptionOpacity = Ease(Math.Clamp((t - 0.90) / 0.10, 0, 1));
                        frame = Compose(current, blurred, foreground, backgroundProgress, foregroundOpacity, foregroundScale,
                            textLayers?.Panel, textLayers?.Title, textLayers?.Description,
                            panelOpacity, titleOpacity, descriptionOpacity);
                    }
                    else
                    {
                        backgroundProgress = Ease(Math.Min(1, t / phase));
                        var foregroundProgress = t <= phase ? 0 : Ease((t - phase) / (1 - phase));
                        foregroundOpacity = 1 - foregroundProgress;
                        var foregroundScale = 1.0 + 0.035 * foregroundProgress;
                        var titleOpacity = 1 - Ease(Math.Clamp((t - phase) / 0.14, 0, 1));
                        var descriptionOpacity = 1 - Ease(Math.Clamp((t - (phase + 0.12)) / 0.14, 0, 1));
                        var panelOpacity = Math.Max(titleOpacity, descriptionOpacity);
                        frame = Compose(blurred, target, foreground, backgroundProgress, foregroundOpacity, foregroundScale,
                            textLayers?.Panel, textLayers?.Title, textLayers?.Description,
                            panelOpacity, titleOpacity, descriptionOpacity);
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

    public string GetModelStatus()
    {
        if (!File.Exists(_modelPath)) return "模型未部署：本地未找到 U²-NetP 模型文件。";
        try
        {
            var info = new FileInfo(_modelPath);
            if (info.Length <= 0 || info.Length > ModelMaxBytes) return $"模型不可用：文件大小异常（{info.Length} bytes）。";
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_modelPath))).ToLowerInvariant();
            if (!hash.Equals(_activeModelSha256, StringComparison.OrdinalIgnoreCase))
                return $"模型不可用：SHA-256 校验失败。当前 {hash[..12]}…，期望 {_activeModelSha256[..12]}…";
            return $"模型已部署且文件校验通过：{info.Length:N0} bytes，SHA-256 {hash[..12]}…；尚需执行推理测试确认运行环境。";
        }
        catch (Exception ex) { return "模型状态检查失败：" + ex.GetType().Name + ": " + ex.Message; }
    }

    public async Task<string> PrepareWallpaperProfileAsync(string wallpaperPath, bool force = false, IProgress<string>? progress = null)
    {
        if (!File.Exists(wallpaperPath)) return "壁纸文件不存在，无法生成主体配置。";
        progress?.Report("正在计算壁纸内容指纹…");
        return await RunStaAsync(() =>
        {
            lock (_profileSync)
            {
                var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(wallpaperPath))).ToLowerInvariant();
                var cachePath = Path.Combine(_profileFolder, hash + ".u2mask.gz");
                if (!force && TryLoadMaskCache(cachePath, hash, out _)) return "已存在有效主体突出配置，跳过重复推理。";
                if (!IsVerifiedLocalModel()) return "生成失败：模型尚未部署或文件校验未通过；壁纸仍可使用普通淡化切换。";
                progress?.Report("正在解码壁纸并执行 U²-NetP 主体分割…");
                var source = LoadBitmap(wallpaperPath);
                var mask = CreateSubjectMask(source, wallpaperPath);
                progress?.Report("主体蒙版已生成，正在写入本地配置缓存…");
                SaveMaskCache(cachePath, hash, mask);
                return $"主体突出配置生成成功：{source.PixelWidth}×{source.PixelHeight}，已保存并可供后续轮调复用。";
            }
        }).ConfigureAwait(false);
    }

    public bool HasValidWallpaperProfile(string wallpaperPath)
    {
        try
        {
            if (!File.Exists(wallpaperPath)) return false;
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(wallpaperPath))).ToLowerInvariant();
            return TryLoadMaskCache(Path.Combine(_profileFolder, hash + ".u2mask.gz"), hash, out _);
        }
        catch { return false; }
    }

    private float[] LoadOrCreateSubjectMask(BitmapSource source, string wallpaperPath, bool force)
    {
        lock (_profileSync)
        {
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(wallpaperPath))).ToLowerInvariant();
            var cachePath = Path.Combine(_profileFolder, hash + ".u2mask.gz");
            if (!force && TryLoadMaskCache(cachePath, hash, out var cached)) return cached;
            var mask = CreateSubjectMask(source, wallpaperPath);
            SaveMaskCache(cachePath, hash, mask);
            return mask;
        }
    }

    private bool TryLoadMaskCache(string path, string wallpaperHash, out float[] mask)
    {
        mask = Array.Empty<float>();
        try
        {
            if (!File.Exists(path)) return false;
            using var file = File.OpenRead(path);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new BinaryReader(gzip);
            if (reader.ReadString() != "U2MASK1" || reader.ReadString() != wallpaperHash) return false;
            var generatedWithModelHash = reader.ReadString();
            if (generatedWithModelHash.Length != 64 || generatedWithModelHash.Any(c => !Uri.IsHexDigit(c))) return false;
            var count = reader.ReadInt32();
            if (count != 320 * 320) return false;
            var values = new float[count];
            for (var i = 0; i < count; i++)
            {
                values[i] = reader.ReadSingle();
                if (float.IsNaN(values[i]) || float.IsInfinity(values[i]) || values[i] < 0 || values[i] > 1) return false;
            }
            mask = values;
            return true;
        }
        catch { return false; }
    }

    private void SaveMaskCache(string path, string wallpaperHash, float[] mask)
    {
        var temporary = path + ".tmp";
        try
        {
            using (var file = File.Create(temporary))
            using (var gzip = new GZipStream(file, CompressionLevel.Optimal))
            using (var writer = new BinaryWriter(gzip))
            {
                writer.Write("U2MASK1");
                writer.Write(wallpaperHash);
                writer.Write(_activeModelSha256);
                writer.Write(mask.Length);
                foreach (var value in mask) writer.Write(value);
            }
            File.Move(temporary, path, true);
        }
        finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch { } }
    }

    private float[] CreateSubjectMask(BitmapSource source, string wallpaperPath)
    {
        if (!File.Exists(_modelPath))
            throw new FileNotFoundException("U²-NetP 模型文件不存在；模型更新可能尚未成功。", _modelPath);
        var modelInfo = new FileInfo(_modelPath);
        if (modelInfo.Length <= 0 || modelInfo.Length > ModelMaxBytes)
            throw new InvalidDataException($"U²-NetP 模型文件大小异常：{modelInfo.Length} bytes。");
        var actualModelHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_modelPath)));
        if (!actualModelHash.Equals(_activeModelSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"U²-NetP 模型 SHA-256 校验失败；期望 {_activeModelSha256}，实际 {actualModelHash}。");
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
        var foregroundPixels = mask.Count(value => value >= 0.5f);
        var foregroundRatio = (double)foregroundPixels / mask.Length;
        if (foregroundRatio < 0.01 || foregroundRatio > 0.98)
            throw new InvalidDataException($"U²-NetP 主体蒙版占比异常：{foregroundRatio:P1}，拒绝生成无效分层动画。");
        _logger.LogInformation("U²-NetP 主体蒙版有效：前景占比 {ForegroundRatio:P1}，图像 {Width}×{Height}。", foregroundRatio, source.PixelWidth, source.PixelHeight);
        return mask;
    }

    private static void ApplyDescriptionOverlayMask(float[] mask, string wallpaperPath)
    {
        // The original wallpaper contains baked text. Exclude that panel from the subject
        // matte so the independent panel/title/description layers can animate in sequence.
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
                    mask[y * 320 + x] = 0;
            }

            // The image credit/license footer is rendered as an independent text layer.
            for (var y = 307; y < 320; y++)
            for (var x = 0; x < 320; x++)
                mask[y * 320 + x] = 0;
        }
        catch
        {
            // Missing or malformed metadata must not prevent a normal transition.
        }
    }

    /// <summary>
    /// Downloads the repository-published model described by the current remote configuration.
    /// Existing verified model files remain usable if every network source fails.
    /// </summary>
    public async Task<string> UpdateModelAsync(ModelDescriptor? descriptor, CancellationToken cancellationToken = default)
    {
        if (descriptor is null) return "远程配置未发布模型版本；保留本地模型。";
        if (string.IsNullOrWhiteSpace(descriptor.Version) || descriptor.Version.Length > 64 ||
            descriptor.SizeBytes <= 0 || descriptor.SizeBytes > ModelMaxBytes ||
            descriptor.Sha256.Length != 64 || descriptor.Sha256.Any(c => !Uri.IsHexDigit(c)))
            return "模型清单字段无效；拒绝下载并保留本地模型。";

        await _modelUpdateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var expectedHash = descriptor.Sha256.ToLowerInvariant();
            if (File.Exists(_modelPath))
            {
                var info = new FileInfo(_modelPath);
                if (info.Length == descriptor.SizeBytes &&
                    Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(_modelPath, cancellationToken))).Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    _activeModelSha256 = expectedHash;
                    return $"主体分割模型已是最新版本：{descriptor.Version}。";
                }
            }

            var failures = new List<string>();
            byte[]? modelBytes = null;
            foreach (var source in ModelDownloadSources)
            {
                try
                {
                    modelBytes = await SafeHttp.GetBytesAsync(source.Url, (int)ModelMaxBytes, cancellationToken,
                        requireImage: false, accept: source.Accept, timeout: TimeSpan.FromSeconds(45));
                    if (modelBytes.Length != descriptor.SizeBytes)
                        throw new InvalidDataException($"模型大小不匹配：收到 {modelBytes.Length}，预期 {descriptor.SizeBytes} bytes。");
                    var actualHash = Convert.ToHexString(SHA256.HashData(modelBytes)).ToLowerInvariant();
                    if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("模型 SHA-256 与远程配置清单不匹配。");
                    _logger.LogInformation("模型已从仓库来源下载并通过 SHA-256 校验：{Host}", new Uri(source.Url).Host);
                    break;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    failures.Add($"{new Uri(source.Url).Host}: {ex.GetType().Name}: {ex.Message}");
                    _logger.LogWarning(ex, "仓库模型下载源失败，继续尝试下一个入口：{Host}", new Uri(source.Url).Host);
                }
            }

            if (modelBytes is null)
                return "模型更新失败，继续使用上一个本地模型：" + string.Join(" | ", failures);

            var tempPath = _modelPath + ".download";
            var backupPath = _modelPath + ".previous";
            var stateTempPath = _modelStatePath + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(tempPath, modelBytes, cancellationToken);
                ValidateOnnxModel(tempPath);
                var stateJson = JsonSerializer.Serialize(new
                {
                    Version = descriptor.Version,
                    Sha256 = expectedHash,
                    SizeBytes = descriptor.SizeBytes,
                    SourceRevision = descriptor.SourceRevision,
                    UpdatedAtUtc = DateTime.UtcNow
                }, new JsonSerializerOptions { WriteIndented = true });
                await File.WriteAllTextAsync(stateTempPath, stateJson, cancellationToken);

                var hadPrevious = File.Exists(_modelPath);
                if (hadPrevious) File.Copy(_modelPath, backupPath, true);
                try
                {
                    File.Move(tempPath, _modelPath, true);
                    File.Move(stateTempPath, _modelStatePath, true);
                }
                catch
                {
                    if (hadPrevious && File.Exists(backupPath)) File.Move(backupPath, _modelPath, true);
                    else if (File.Exists(_modelPath)) File.Delete(_modelPath);
                    throw;
                }

                _activeModelSha256 = expectedHash;
                try { if (File.Exists(backupPath)) File.Delete(backupPath); } catch { }
                _logger.LogInformation("主体分割模型更新成功：{Version}，SHA-256 {Sha256}", descriptor.Version, expectedHash);
                return $"主体分割模型已更新：{descriptor.Version}（SHA-256 {expectedHash[..12]}…）。";
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                try { if (File.Exists(stateTempPath)) File.Delete(stateTempPath); } catch { }
            }
        }
        finally { _modelUpdateGate.Release(); }
    }

    private void TryDeployBundledModel()
    {
        try
        {
            var pluginDirectory = Path.GetDirectoryName(typeof(WallpaperTransitionService).Assembly.Location) ?? AppContext.BaseDirectory;
            var bundledPath = Path.Combine(pluginDirectory, "Data", "Models", "u2netp.onnx");
            if (!File.Exists(bundledPath)) return;

            var info = new FileInfo(bundledPath);
            if (info.Length <= 0 || info.Length > ModelMaxBytes) return;
            var bundledHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(bundledPath))).ToLowerInvariant();
            if (!bundledHash.Equals(LegacyModelSha256, StringComparison.OrdinalIgnoreCase)) return;

            if (IsVerifiedLocalModel()) return;
            ValidateOnnxModel(bundledPath);

            var temporary = _modelPath + ".bundled";
            File.Copy(bundledPath, temporary, true);
            File.Move(temporary, _modelPath, true);
            _activeModelSha256 = bundledHash;
            var state = JsonSerializer.Serialize(new
            {
                Version = "u2netp-bundled-309c8469",
                Sha256 = bundledHash,
                SizeBytes = info.Length,
                SourceRevision = "bundled-in-cipx",
                UpdatedAtUtc = DateTime.UtcNow
            }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_modelStatePath, state);
            _logger.LogInformation("已从插件包本地部署并验证 U²-NetP 模型：{Bytes} bytes，SHA-256 {Sha256}", info.Length, bundledHash);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "从插件包部署 U²-NetP 模型失败；仍保留现有模型和远程更新路径。");
        }
    }

    private void LoadModelState()
    {
        try
        {
            if (!File.Exists(_modelStatePath)) return;
            using var document = JsonDocument.Parse(File.ReadAllText(_modelStatePath));
            var root = document.RootElement;
            if (root.TryGetProperty("Sha256", out var hash) && hash.ValueKind == JsonValueKind.String &&
                hash.GetString() is string value && value.Length == 64 && value.All(Uri.IsHexDigit))
                _activeModelSha256 = value.ToLowerInvariant();
        }
        catch (Exception ex) { _logger.LogWarning(ex, "本地模型版本记录损坏；仍会使用旧模型哈希进行验证。"); }
    }

    private bool IsVerifiedLocalModel()
    {
        try
        {
            if (!File.Exists(_modelPath)) return false;
            var info = new FileInfo(_modelPath);
            if (info.Length <= 0 || info.Length > ModelMaxBytes) return false;
            var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_modelPath)));
            return actual.Equals(_activeModelSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static void ValidateOnnxModel(string path)
    {
        using var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_BASIC, IntraOpNumThreads = 1 };
        using var session = new InferenceSession(path, options);
        var input = session.InputMetadata.Values.FirstOrDefault();
        var output = session.OutputMetadata.Values.FirstOrDefault();
        if (input is null || !input.Dimensions.SequenceEqual(new[] { 1, 3, 320, 320 }))
            throw new InvalidDataException("ONNX 模型输入张量不符合 U²-NetP [1,3,320,320] 约定。");
        if (output is null || !output.Dimensions.SequenceEqual(new[] { 1, 1, 320, 320 }))
            throw new InvalidDataException("ONNX 模型输出张量不符合 U²-NetP [1,1,320,320] 约定。");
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

    private static TransitionTextLayers? CreateTextLayers(string wallpaperPath)
    {
        var metadataPath = Path.ChangeExtension(wallpaperPath, ".source.json");
        if (!File.Exists(metadataPath)) return null;
        using var document = JsonDocument.Parse(File.ReadAllText(metadataPath));
        var root = document.RootElement;
        string Read(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
        if (!root.TryGetProperty("Layout", out var layoutValue) || !layoutValue.TryGetInt32(out var layout))
            return null;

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
        var panel = RenderLayer(dc =>
        {
            var brush = new SolidColorBrush(Color.FromArgb(248, 8, 15, 28));
            var rect = layout switch
            {
                0 => new Rect(72, 660, 1120, 340),
                1 => new Rect(1330, 0, 590, height),
                2 => new Rect(0, 760, width, 320),
                3 => new Rect(1180, 0, 740, height),
                _ => Rect.Empty
            };
            if (!rect.IsEmpty) dc.DrawRectangle(brush, null, rect);
        });
        var title = RenderLayer(dc =>
        {
            switch (layout)
            {
                case 0: DrawOverlayText(dc, schoolName, 58, new Rect(112, 710, 1020, 100), true); break;
                case 1: DrawOverlayText(dc, schoolName, 52, new Rect(1380, 170, 480, 220), true); break;
                case 2: DrawOverlayText(dc, schoolName, 52, new Rect(76, 800, 800, 85), true); break;
                case 3: DrawOverlayText(dc, schoolName, 52, new Rect(1250, 190, 600, 190), true); break;
            }
        });
        var details = RenderLayer(dc =>
        {
            switch (layout)
            {
                case 0:
                    DrawOverlayText(dc, location, 29, new Rect(116, 820, 1000, 55), false);
                    DrawOverlayText(dc, introduction, AdaptiveFontSize(introduction, 1000, 70, 21 * imageResolutionScale), new Rect(116, 885, 1000, 70), false);
                    break;
                case 1:
                    DrawOverlayText(dc, location, 27, new Rect(1380, 420, 470, 100), false);
                    DrawOverlayText(dc, introduction, AdaptiveFontSize(introduction, 470, 250, 18 * imageResolutionScale), new Rect(1380, 540, 470, 250), false);
                    break;
                case 2:
                    DrawOverlayText(dc, location, 26, new Rect(80, 895, 700, 50), false);
                    DrawOverlayText(dc, introduction, AdaptiveFontSize(introduction, 980, 130, 19 * imageResolutionScale), new Rect(850, 810, 980, 130), false);
                    break;
                case 3:
                    DrawOverlayText(dc, location, 27, new Rect(1250, 420, 600, 65), false);
                    DrawOverlayText(dc, introduction, AdaptiveFontSize(introduction, 600, 260, 18 * imageResolutionScale), new Rect(1250, 520, 600, 260), false);
                    break;
            }
            DrawOverlayText(dc, credit, 12, new Rect(35, 1038, 1850, 28), false);
        });
        return new TransitionTextLayers(panel, title, details);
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
        double panelOpacity = 0, double titleOpacity = 0, double descriptionOpacity = 0)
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
            if (textPanel is not null && panelOpacity > 0)
            {
                dc.PushOpacity(panelOpacity);
                dc.DrawImage(textPanel, rect);
                dc.Pop();
            }
            if (titleLayer is not null && titleOpacity > 0)
            {
                dc.PushOpacity(titleOpacity);
                dc.DrawImage(titleLayer, rect);
                dc.Pop();
            }
            if (descriptionLayer is not null && descriptionOpacity > 0)
            {
                dc.PushOpacity(descriptionOpacity);
                dc.DrawImage(descriptionLayer, rect);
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
