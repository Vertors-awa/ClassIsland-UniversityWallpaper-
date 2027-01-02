using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
namespace ClassIsland.UniversityWallpaper.Services;
public sealed class WallpaperController
{
    private const uint SpiGetDesktopWallpaper = 0x0073, SpiSetDesktopWallpaper = 0x0014;
    private const uint SpifUpdateIniFile = 0x01, SpifSendChange = 0x02;
    private const int MaxPath = 32768;
    private const string DesktopKey = @"Control Panel\Desktop";
    private readonly string _wallpapersFolder, _backupFile, _backupImageBase, _activeManifestFile;
    private readonly ILogger _logger;
    public bool HasBackup => File.Exists(_backupFile);
    public bool HasAvailableWallpaper => GetLatestWallpaperPath() is not null;
    public bool IsLatestApplied
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            var latest = GetLatestWallpaperPath();
            if (latest is null) return false;
            var buffer = new StringBuilder(MaxPath);
            return SystemParametersInfoGet(SpiGetDesktopWallpaper, (uint)buffer.Capacity, buffer, 0) &&
                   string.Equals(Path.GetFullPath(buffer.ToString()), Path.GetFullPath(latest), StringComparison.OrdinalIgnoreCase);
        }
    }
    public WallpaperController(string configFolder, ILogger logger)
    {
        _wallpapersFolder = Path.Combine(configFolder, "Wallpapers");
        _backupFile = Path.Combine(configFolder, "original-wallpaper.json");
        _backupImageBase = Path.Combine(configFolder, "original-wallpaper.backup");
        _activeManifestFile = Path.Combine(_wallpapersFolder, "active-resource.json");
        _logger = logger; Directory.CreateDirectory(_wallpapersFolder);
    }
    public string? GetLatestWallpaperPath()
    {
        if (!Directory.Exists(_wallpapersFolder)) return null;
        if (File.Exists(_activeManifestFile))
        {
            try
            {
                using var manifest = JsonDocument.Parse(File.ReadAllText(_activeManifestFile));
                var root = manifest.RootElement;
                var active = ReadManifestFile(root, "ActiveFileName");
                if (IsUsableManifestResource(active)) return active;
                var previous = ReadManifestFile(root, "PreviousFileName");
                if (IsUsableManifestResource(previous)) return previous;
                return null; // A manifest exists: never select an uncommitted newer/orphaned file.
            }
            catch
            {
                _logger.LogWarning("活动壁纸资源清单损坏；不自动提升未提交的缓存文件。");
                return null;
            }
        }

        // One-time compatibility fallback for installations created before the manifest existed.
        return Directory.EnumerateFiles(_wallpapersFolder).Where(IsCompleteWallpaperResource)
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }

    private string? ReadManifestFile(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        var fileName = value.GetString();
        if (string.IsNullOrWhiteSpace(fileName) || !string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal))
            return null;
        return Path.Combine(_wallpapersFolder, fileName);
    }

    private static bool IsUsableManifestResource(string? path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(path) &&
        IsCompleteWallpaperResource(path) && new FileInfo(path).Length > 0;

    public string? GetCurrentWallpaperPath()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var buffer = new StringBuilder(MaxPath);
        return SystemParametersInfoGet(SpiGetDesktopWallpaper, (uint)buffer.Capacity, buffer, 0) ? buffer.ToString() : null;
    }

    public string? GetOriginalBackupImagePath()
    {
        try
        {
            if (!File.Exists(_backupFile)) return null;
            var backup = JsonSerializer.Deserialize<WallpaperBackup>(File.ReadAllText(_backupFile));
            return !string.IsNullOrWhiteSpace(backup?.BackupImagePath) && File.Exists(backup.BackupImagePath)
                ? backup.BackupImagePath
                : !string.IsNullOrWhiteSpace(backup?.Path) && File.Exists(backup.Path) ? backup.Path : null;
        }
        catch { return null; }
    }

    public void PrepareForTransition() => CaptureOriginalIfNeeded();
    public bool ApplyTransitionFrame(string path) => OperatingSystem.IsWindows() && File.Exists(path) && SetWallpaper(path);

    public bool ApplyLatest()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var image = GetLatestWallpaperPath();
        if (image is null) { _logger.LogWarning("壁纸目录中没有图片：{Folder}", _wallpapersFolder); return false; }
        try
        {
            CaptureOriginalIfNeeded();
            if (!SetWallpaper(image)) throw new InvalidOperationException("Windows 拒绝设置桌面壁纸。");
            _logger.LogInformation("已应用校园壁纸：{Image}", Path.GetFileName(image)); return true;
        }
        catch (Exception ex) { _logger.LogError(ex, "应用校园壁纸失败。"); return false; }
    }
    public bool Restore()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(_backupFile)) return false;
        try
        {
            var backup = JsonSerializer.Deserialize<WallpaperBackup>(File.ReadAllText(_backupFile))
                         ?? throw new InvalidDataException("原壁纸备份文件无效。");
            var restorePath = !string.IsNullOrWhiteSpace(backup.BackupImagePath) && File.Exists(backup.BackupImagePath)
                ? backup.BackupImagePath : backup.Path;
            if (!string.IsNullOrWhiteSpace(restorePath) && !File.Exists(restorePath))
                throw new FileNotFoundException("原壁纸图片及其备份均不存在。", restorePath);
            using (var key = Registry.CurrentUser.CreateSubKey(DesktopKey))
            {
                if (key is not null)
                {
                    key.SetValue("WallpaperStyle", backup.WallpaperStyle ?? "10");
                    key.SetValue("TileWallpaper", backup.TileWallpaper ?? "0");
                }
            }
            if (!SetWallpaper(restorePath ?? string.Empty))
                throw new InvalidOperationException("Windows 拒绝恢复原桌面壁纸。");
            File.Delete(_backupFile);
            if (!string.IsNullOrWhiteSpace(backup.BackupImagePath) && File.Exists(backup.BackupImagePath))
                File.Delete(backup.BackupImagePath);
            _logger.LogInformation("已恢复原桌面壁纸。"); return true;
        }
        catch (Exception ex) { _logger.LogError(ex, "恢复原桌面壁纸失败，保留备份供下次重试。"); return false; }
    }
    private void CaptureOriginalIfNeeded()
    {
        if (File.Exists(_backupFile)) return;
        var buffer = new StringBuilder(MaxPath);
        if (!SystemParametersInfoGet(SpiGetDesktopWallpaper, (uint)buffer.Capacity, buffer, 0))
            throw new InvalidOperationException("无法读取当前桌面壁纸。");
        var originalPath = buffer.ToString();
        var backupImagePath = string.Empty;
        if (File.Exists(originalPath))
        {
            backupImagePath = _backupImageBase + Path.GetExtension(originalPath);
            File.Copy(originalPath, backupImagePath, true);
        }
        using var key = Registry.CurrentUser.OpenSubKey(DesktopKey);
        var backup = new WallpaperBackup(originalPath, backupImagePath,
            key?.GetValue("WallpaperStyle")?.ToString(), key?.GetValue("TileWallpaper")?.ToString());
        var temp = _backupFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(backup)); File.Move(temp, _backupFile, true);
    }
    private bool SetWallpaper(string path)
    {
        if (!SystemParametersInfoSet(SpiSetDesktopWallpaper, 0, path, SpifUpdateIniFile | SpifSendChange))
        {
            var error = Marshal.GetLastWin32Error();
            _logger.LogError("SystemParametersInfo 设置桌面壁纸失败，Win32 错误码：{ErrorCode}", error);
            return false;
        }

        // SPI_SUCCESS 仅表示调用被接受；再读取系统当前壁纸，确认目标路径已生效。
        var buffer = new StringBuilder(MaxPath);
        if (!SystemParametersInfoGet(SpiGetDesktopWallpaper, (uint)buffer.Capacity, buffer, 0))
        {
            _logger.LogWarning("壁纸设置调用已返回成功，但无法回读当前桌面壁纸。Win32 错误码：{ErrorCode}", Marshal.GetLastWin32Error());
            return false;
        }
        var current = buffer.ToString();
        var expected = string.IsNullOrWhiteSpace(path) ? string.Empty : Path.GetFullPath(path);
        var actual = string.IsNullOrWhiteSpace(current) ? string.Empty : Path.GetFullPath(current);
        if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError("壁纸设置调用已返回成功，但系统当前壁纸路径不匹配。目标：{Expected}；实际：{Actual}", expected, actual);
            return false;
        }
        return true;
    }
    private static bool IsCompleteWallpaperResource(string path) =>
        IsSupportedImage(path) && File.Exists(Path.ChangeExtension(path, ".source.json"));
    private static bool IsSupportedImage(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".bmp";
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoGet(uint action, uint param, StringBuilder value, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoSet(uint action, uint param, string value, uint flags);
    private sealed record WallpaperBackup(string Path, string BackupImagePath, string? WallpaperStyle, string? TileWallpaper);
}