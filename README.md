# 大学校园动态壁纸（ClassIsland 插件）

适配目标：**ClassIsland 2.0.1.1 / ClassIsland.PluginSdk 2.0.1.1 / ClassIsland.Core 2.0.1.1**，Windows x64，.NET 8。

## 当前功能

- 读取 ClassIsland 课程状态：课间和放学后展示校园壁纸，上课时恢复原壁纸。
- 准备上课恢复逻辑对齐 ClassIsland「上下课提醒」：读取提醒提供方的全局设置，并按科目、时间点、课表、时间表的附加设置优先级解析下一节课的有效提前量；遵循准备上课提醒启用开关。
- 设置页提供全局自动管理开关，以及“测试：开启壁纸”“测试：关闭壁纸”两个按钮。测试模式不屏蔽课程状态管理；准备上课或上课会自动结束测试并恢复原壁纸。
- 从 Wikidata 查询中国大陆高等教育机构资料；内置 Wikimedia Commons 图片源，并支持用户自定义普通网页（OpenGraph/图片标签）、RSS/Atom 和 JSON API 来源。
- 自定义来源可添加、启用/停用、删除及上移/下移排序；按顺序尝试，单一来源失败不会中断后续来源。JSON API 支持配置图片、标题、许可、作者和来源页面字段路径；网址可使用 `{query}` 占位符传入学校名称。
- 图片来源默认执行严格许可过滤，只接受可识别的 CC BY / CC BY-SA、CC0 或公有领域许可；要求署名的图片必须提供作者信息。普通网页图片若没有许可元数据，不会自动使用。
- 自动生成 1920×1080 桌面壁纸，画面包含学校名称、位置、简介和图片署名；每张壁纸旁保存来源、作者、许可及检索时间 JSON 元数据。
- 图片按 URL 哈希缓存；记录已展示学校以降低重复率；在线请求失败时保留并继续使用本地已生成壁纸。
- 原桌面壁纸图片及注册表样式会在首次替换前备份；恢复成功后才删除备份。

## 安装

在 ClassIsland 2.x 的插件设置中选择“从本地安装”，导入构建产物 ClassIsland.UniversityWallpaper.cipx，然后重启 ClassIsland。

## 数据与网络

首次运行及缓存到期时需要访问 Wikidata Query Service、已启用的自定义来源和 Wikimedia Commons。Wikidata/Wikimedia Commons 返回的数据、图片可用性和服务速率受其服务状态影响。图片只按可识别的许可元数据进行自动筛选；自动筛选不等于人工逐张核验照片内容与权利链，来源 JSON 会保留核验信息供用户追溯。自定义来源目前按顺序逐个读取，网页模式以 OpenGraph/Twitter 图片元数据或首个图片标签为候选；RSS/Atom 读取媒体附件；JSON API 读取 items/results 数组或根对象。自定义地址仅允许 HTTP/HTTPS，并限制重定向和响应体大小。

## 配置目录

- Wallpapers/：合成后的桌面壁纸
- Cache/：原始图片缓存
- settings.json：全局管理开关、刷新时间和自定义来源配置（含排序、启用状态及 JSON 字段映射）
- history.json：已展示高校记录
- original-wallpaper.json 和 original-wallpaper.backup.*：原壁纸恢复备份

## 兼容性与验证

工程固定引用 ClassIsland 2.0.1.1，不应升级 SDK/Core 版本，否则需重新验证插件 AssemblyRef。CI 只能验证构建和打包；尚需在实际 ClassIsland 2.0.1.1 环境验证设置页加载、课程状态事件、附加设置反射读取、Windows 壁纸应用与恢复。
