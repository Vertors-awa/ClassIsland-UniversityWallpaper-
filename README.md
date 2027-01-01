# 大学校园动态壁纸（ClassIsland 插件）

首个可构建版本 0.1.0.0 面向 ClassIsland 2.0.1.1，使用 .NET 8 / Windows x64，固定 ClassIsland.PluginSdk 与 ClassIsland.Core 为 2.0.1.1。

## 当前功能
- 订阅 ClassIsland 2.0.1.1 的课程计时与状态事件。
- 课间及放学状态应用本地校园图片。
- 上课状态，以及按官方准备上课提醒默认室内 60 秒阈值镜像判断的准备上课阶段，恢复原壁纸。
- 首次切换前备份原壁纸路径和 Windows 壁纸样式；恢复成功后删除备份。
- ClassIsland 退出时不主动恢复，以便放学后的壁纸持续显示到次日准备上课阶段。
- 启动时同步当前课程状态。

## 图片目录
将授权可用的 JPG、JPEG、PNG 或 BMP 图片放入插件配置目录下的 Wallpapers 文件夹。插件首次启动时会创建该目录。当前版本选择最近修改的图片。

## 尚未实现
高校官方来源检索、授权元数据审核、自动下载与缓存去重、校园文字资料抓取、自动排版合成、设置页面、完整实机验证均未完成。本版本是本地图片切换首版，不代表原始完整需求已全部完成。

## 构建
Windows x64 + .NET 8 SDK：dotnet publish .\ClassIsland.UniversityWallpaper.csproj -c Release -p:CreateCipx=true
输出目录为项目目录下的 cipx 文件夹。