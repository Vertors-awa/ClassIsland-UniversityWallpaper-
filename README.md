# 大学校园动态壁纸（ClassIsland 插件）

版本：**0.3.0.0**  
兼容基线：**ClassIsland 2.0.1.1 / ClassIsland.PluginSdk 2.0.1.1 / ClassIsland.Core 2.0.1.1**，Windows x64，.NET 8。

## 功能
- 课间和放学后展示高校校园壁纸；准备上课及上课时恢复原壁纸。
- 首次启动使用随插件发布的 31 所高校基础目录（覆盖部分重点高校，不是完整全国高校名录），不再要求先连接 Wikidata。
- Wikidata 仅作为可选目录补充来源；连接失败、超时或不可达时，不阻断内置目录、缓存目录和自定义图片源。
- 图片源与高校目录解耦。用户可配置国内可访问的高校官网、RSS/Atom 或 JSON API；自定义来源不依赖 Wikidata。
- 校园图片刷新会遍历当前筛选后的完整高校目录，不再只随机尝试前 40 所；单所学校的图片下载或生成失败会记录原因并继续尝试其他学校，不会中止整轮刷新。 同一高校的某张图片下载或分辨率校验失败时，还会排除该 URL 并继续尝试同校的其他候选来源。
- Wikimedia Commons 图片检索作为可选补充，不是首次启动前置条件。
- 用户启用“国际图片来源”后，除 Wikimedia Commons 外，还会查询 Openverse 的 CC BY、CC BY-SA、CC0 摄影图片索引；只接受有作者/来源页面、至少 320×180 且标题/标签同时能证明高校机构与校园场景的候选；不再因固定 1200×675 门槛或横向比例直接淘汰图片。Openverse 不作为大陆网络可达性保证，也不会在国际来源关闭时访问。
- 图片筛选仅接受可识别的 CC BY、CC BY-SA、CC0 或公有领域许可；CC BY/CC BY-SA 图片必须有作者信息。网页级版权声明不能自动证明其中每张图片均有相同许可。
- 首次使用由用户在设置页手动拉取一次校园壁纸与介绍文字；首次拉取成功后才启用后台静默更新。此后按刷新间隔自动获取新资源，不弹窗、不打断使用；更新失败保留现有可用版本。
- 手动拉取后显示结构化结果：高校名称/所在地/简介、图片标题与来源、许可/作者署名、元数据保存状态，以及新资源是已应用还是仅缓存；失败时显示失败原因、尝试数量和旧缓存保留状态，并展示最近一次成功拉取时间。失败不会推进成功刷新时间，也不会错误启用首次拉取门槛。
- 图片缓存、已展示学校历史和已生成壁纸保存在插件配置目录；离线时继续使用已有壁纸。若本地没有任何可用图片，离线环境不能凭空生成新照片。
- 生成 1920×1080 壁纸，介绍文字（高校名称、所在地、简介及图片署名/许可）继续嵌入壁纸；每张图片与对应 `.source.json` 作为同一资源版本发布。图片和元数据完整落盘后，才原子更新 `Wallpapers/active-resource.json` 活动资源指针；清单同时保留上一可用版本。生成中断、元数据/图片发布失败或活动指针提交失败时，读取端继续使用旧活动版本，不会按文件修改时间误选未提交的新文件。历史去重记录属于辅助数据，写入失败不会回滚已提交的有效资源。

## GitHub 远程配置与热更新

- 默认从本项目仓库 `Vertors-awa/ClassIsland-UniversityWallpaper-` 的 `Data/remote-config.json` 拉取配置；优先使用 GitHub Contents API 的 raw 响应，再回退 jsDelivr 和 raw.githubusercontent.com，不需要用户另填仓库地址。
- 远程配置同时携带模型版本、SHA-256、字节数和上游修订标识。插件解析并验证配置版本后，立即并行启动仓库模型下载，同时完成配置缓存；模型更新失败不会使有效配置回滚，也不会删除旧模型。
- 设置页提供“启用 GitHub 远程配置”开关和“立即检查并热更新”按钮。默认启用；启动时检查一次，之后每 6 小时检查一次。用户关闭后不再应用远程配置，插件继续使用本地设置、内置目录、本地自定义来源和已有壁纸缓存。
- 远程配置仅允许增加高校目录条目、管理远程图片来源及其优先级、增加图片标题拒绝关键词。远程来源按远程优先级尝试，再尝试用户本地自定义来源。
- 远程配置不能覆盖本地功能开关、用户个人设置、账号凭据，也不能提供可执行代码、任意脚本或插件程序集。
- 配置使用 JSON，包含 `schemaVersion`、单调递增的 `revision` 和 `configVersion`。下载限制为 1 MB；只接受 HTTPS 远程来源；对高校条目、来源类型、数量和字段长度进行校验。
- 远程筛选规则只允许增加拒绝条件，不允许远程放宽现有大学照片筛选与图片授权规则。所有图片仍须通过既有许可、作者信息和来源验证。
- 只有校验通过的配置才会原子写入本地缓存；保留上一份有效配置备份。网络失败、配置损坏、schema 不兼容或版本倒退时继续使用最后一份有效配置/本地配置。
- 新安装且尚无远程配置缓存时，若网络不可达，会读取随插件发布并经同一 schema 校验的 `Data/remote-config.json` 作为离线初始配置；联网恢复后再检查更新。
- 网络层逐跳检查 HTTP/HTTPS 重定向目标；连接时重新解析并只连接经公网地址过滤的 IP，直接连接已校验 IP 以避免 DNS 重绑定。混合 DNS 回答只忽略非公网地址，全部地址均非公网时拒绝连接。为避免系统代理绕过目标主机 DNS/IP 校验，该网络层不使用系统 HTTP 代理；TLS 证书验证保持默认开启。
- 配置热更新后，若当前处于课间或放学状态，会触发一次内容刷新；准备上课和上课状态的壁纸恢复优先级不变。
- 大陆网络优先使用 `api.github.com` 的仓库 Contents API；若 API 下载失败，依次回退 jsDelivr 和 raw.githubusercontent.com。GitHub API 的大陆测试样本很少，不能承诺所有运营商和时段均可达；raw.githubusercontent.com 在 GreatFire 最近 90 天测量中 8/9 次受干扰，因此只作为末级回退。连接失败不会阻断本地功能。关闭远程配置不会删除本地缓存文件或已下载模型。

示例文件：`Data/remote-config.json`。提高远程配置版本时，必须递增 `revision`；相同修订号内容变化会被拒绝。

## 全国省级招考网站高校资料发现

- 新增全国 31 个省（自治区、直辖市）教育招生考试机构官方入口索引，入口清单依据中国教育考试网“省级教育考试机构”官方友情链接整理：https://wsk.neea.edu.cn/xhtml1/folder/1508/113-1.htm。
- 插件默认启用省级招考资料发现。每次内容刷新轮换检查 5 个省级入口，避免一次启动并发访问全部 31 个网站；轮换完成后继续下一批。
- 解析首页及少量“招生院校/院校介绍/高校名单/招生章程/志愿填报”等相关栏目链接，只收录页面中明确标注为大学、学院、高等专科学校或职业技术学校的链接，并缓存发现结果。
- 省级招考网站仅作为高校名称及院校资料页面的发现入口。发现的链接可能是招生资料页，不一定是学校官网；插件不会把它直接当作图片下载地址，也不会把招考网页中的图片视为已获授权。
- 招生章程/学校资料可帮助核验学校全称、办学层次和校址；学校官网与校园图片仍需独立核验，图片仍必须通过原有许可筛选。
- 解析采用通用 HTML 链接规则，不能保证覆盖由 JavaScript 动态加载、登录、验证码或特殊接口提供的所有学校资料。无法解析的网站会跳过，不影响内置目录及其他来源。
- 资料目录缓存位于 `Cache/provincial-universities.json`，轮换进度位于 `Cache/provincial-scan-state.json`。设置项 `EnableProvincialAdmissionsSources` 可关闭该发现来源。

## MonoRoll 补充图库与自动筛选

- 仅在内置高校目录、用户自定义图片源没有返回可用图片时，尝试 MonoRoll；从其公开模块和图库清单动态读取，不把第三方图库清单打包进插件。
- MonoRoll 图片按图库说明采用 **CC BY-NC-SA 4.0**。生成壁纸保留作品名、作者、图库来源、许可名称和许可链接；修改后的作品遵循相同许可，且仅用于非商业用途。
- 图片进入下载和缓存前执行严格标题筛选：先剔除小学、中学、初高中、培训/补习、考场、课桌等明显非大学场景；只保留明确包含当前高校全名的项目，或同时出现大学/学院/高校等办学层级标记和校园/校门/操场/教学楼/图书馆/宿舍/校区等校园场景标记的项目。
- “校门”“操场”“教学楼”“校园”等泛化标题本身不构成大学身份依据；无法确认的项目直接跳过，不下载、不缓存、不生成壁纸。
- 该规则是基于图库元数据的保守自动筛选，不是图像识别模型；图库没有提供学校归属字段，因此会牺牲召回率，宁可漏掉真实大学照片，也不将无法确认的普通校园照片用于壁纸。对当前上游清单进行规则试筛时，535 条记录中没有项目满足“办学层级 + 校园场景”双重条件；因此该源会被接入并自动检查，但在上游补充更明确标题前可能不会提供可用壁纸。
- MonoRoll 及其图床可能受大陆网络线路影响；连接失败时自动回退，不阻塞已有缓存和其他来源。

## 中国大陆网络说明
本版本不把 Wikidata、Wikimedia Commons 或其图片 CDN 作为首次启动的硬依赖。内置高校目录负责首次启动；自定义来源可配置为当前校园网/家庭宽带能够访问的国内网站或接口。国际来源可能因运营商、DNS、网络策略或服务状态而不可达，失败时应跳过并继续其他来源。

模型下载的大陆网络判断（2027-01-01核对）：
- [GreatFire 对 huggingface.co 的测量](https://en.greatfire.org/https/huggingface.co)：最近 90 天 17/17 次有效测试失败，不作为插件运行时下载入口。
- [GreatFire 对 raw.githubusercontent.com 的测量](https://en.greatfire.org/https/raw.githubusercontent.com)：最近 90 天 8/9 次有效测试受干扰，因此只作为末级回退。
- [GreatFire 对 api.github.com 的测量](https://en.greatfire.org/https/api.github.com)：最近 90 天 3/3 次有效测试正常，但样本量很小。
- [GreatFire 对 cdn.jsdelivr.net 的测量](https://en.greatfire.org/https/cdn.jsdelivr.net)：最近 90 天 1/5 次有效测试受干扰，作为 API 失败时的第二入口。
- [Hugging Face 官方下载文档](https://huggingface.co/docs/hub/zh/models-downloading)说明模型文件可能重定向到独立存储/CDN；只允许 Hub 主域名不足以保证文件下载。
- 插件运行时不再访问 Hugging Face 下载模型，而是从本仓库获取已校验模型。

“国内优先”不等于保证任意国内网站都可访问。高校官网公开展示图片不代表图片获得转载或再分发授权；插件不会因为网站位于中国大陆或属于高校官网就放宽许可过滤。

## 自定义来源
- `website`：仅接受 HTML 图片元素自身携带的 `data-license`、`data-author`（或 `data-artist`）和图片地址；网页级版权声明不足以证明图片授权。
- `feed`：RSS/Atom 媒体附件及许可元数据。
- `json`：JSON API，可配置图片 URL、标题、许可、许可 URL、作者和来源页面字段路径。
- Endpoint 支持 `{query}` 占位符，运行时替换为学校名称。
- 来源按配置顺序尝试；单一来源失败不应阻断其他来源。

## 网络与安全
HTTP/HTTPS 地址及重定向目标均需验证；拒绝本机、内网、链路本地和保留地址；检查 DNS 解析结果；响应体设大小限制；图片下载检查媒体类型和文件签名。这些措施降低误配置和 SSRF 风险，但不是对恶意 DNS/网络环境的绝对安全保证。

## 安装
在 ClassIsland 插件设置中选择“从本地安装”，导入 `ClassIsland.UniversityWallpaper.cipx`，然后重启 ClassIsland。

## 数据目录
- `Wallpapers/`：已完整发布的校园壁纸；每张图片必须有同名 `.source.json` 介绍/来源元数据；`active-resource.json` 原子记录当前版本与上一版本
- `Cache/`：图片、高校目录缓存及资源生成中的临时文件
- `settings.json`：自动管理开关、自定义来源及首次手动资源拉取状态
- `history.json`：已展示高校记录
- `*.source.json`：壁纸来源与许可元数据
- `original-wallpaper.*`：原壁纸恢复备份

## 兼容性验证
工程继续固定引用 ClassIsland 2.0.1.1，不升级 SDK/Core。CI 构建成功不等于实机兼容；仍需在 ClassIsland 2.0.1.1 环境验证设置页、课程状态事件、准备上课提醒设置解析以及 Windows 壁纸恢复。

## 全国重点高校官方资料发现

- 内置教育部历史“985工程”名单 39 所及“211工程”名单 112 所，985 学校同时标记为 211；名单来源为教育部公布的历史工程名单。
- 使用中国研究生招生信息网（研招网）院校库作为全国招生单位目录入口，按页轮换扫描；同时保留 31 个省级教育考试机构入口。
- 从院校介绍页提取学校官网链接，再访问学校官网，识别校园风光、校园风貌、校园文化、校区介绍、学校简介和图片新闻等栏目链接。
- 学校名单用于覆盖保障，不代表每所学校官网均已成功发现或已获得图片授权。官网栏目发现与图片下载、许可审核是独立步骤。
- 目前按批次发现，每次刷新只处理有限页面和学校，缓存发现结果；访问失败不会阻断已有壁纸缓存。
- 985/211 名单是历史工程身份标签，不代表当前“双一流”名单，也不将其作为高校办学资质的唯一依据。

官方依据：
- 教育部“985工程”学校名单：https://www.moe.gov.cn/srcsite/A22/s7065/200612/t20061206_128833.html
- 教育部“211工程”学校名单：https://www.moe.gov.cn/srcsite/A22/s7065/200512/t20051223_82762.html
- 研招网院校库：https://yz.chsi.com.cn/sch/


## 壁纸切换动画

- 壁纸切换采用 1200 ms 自适应缓动过渡：切换到校园壁纸时先过渡背景，再淡入主体；恢复原壁纸时先过渡背景，再淡出校园主体。介绍文字和图片署名嵌入同一张校园壁纸，并在主体蒙版中强制保留文字面板区域，使文字随对应壁纸整体显现/消失，不会提前切换、模糊或与图片错配。
- 主体分割使用本地 主体分割由 GitHub Actions 资源处理工作流预生成；插件端不再携带模型或 ONNX Runtime。主体 PNG 与 Mask 随资源包分发，缺少主体素材时自动回退普通淡化。
 Actions 将二者作为同一个 Git commit 发布，避免把半写入文件推送到仓库。
- 上游下载优先使用 rembg 官方 GitHub Release，其次 HF-Mirror，最后 Hugging Face Hub。HF 上游 revision 元数据不可用时使用可追溯的 release 标识，不影响模型字节的 SHA-256 校验。
- 同步工作流除强制验证 GitHub Contents API 主下载入口外，还会独立探测 jsDelivr 和 raw.githubusercontent.com，并记录最终 URL 与 SHA-256 结果。备用 CDN 探测失败只产生警告，不阻断模型同步。
- 如果本轮远程配置获取失败，插件会使用上一次已验证并缓存的模型清单重试模型下载；不会使用本轮未通过校验的配置，也不会覆盖本地旧模型。
- 大陆网络可达性仍须以不同运营商和实际设备测试为准。GitHub Actions runner 的路由探测只能验证仓库端点在 runner 所处网络可用，不能代表中国大陆用户网络。


## 高校官网与省级招考平台图片源（个人本机使用）

- 图片发现优先级：985 高校官网 → 211 高校官网 → 其它高校官网 → 省级教育考试院/招生考试院院校目录页 → 用户配置的来源 → MonoRoll → 可选国际来源。
- 从高校官方主页及其校园风光、校园美图、校园文化、校区介绍等栏目发现图片；只接受 HTTPS 官方站点页面，并限制学校图片页在已核验学校域名及其子域名范围内。
- 省级招考来源沿用 `Data/provincial-admissions.json` 的 31 个省级入口，分批扫描；保留学校目录页来源链路，仅从当前学校名称附近的图片上下文提取候选，避免将同页其它院校图片错配。
- 高校官方主页/招生页图片的默认用途为用户本机个人、非商业壁纸缓存，不上传、不再分发；设置页可单独关闭。来源页面、原图 URL、学校和来源机构会写入配套元数据。
- 若页面明确声明禁止下载、禁止转载或未经许可不得使用，则跳过。此开关不代表图片取得了可向公众再分发的开放许可，也不改变来源网站条款；用户应遵守适用法律及站点声明。
- 图片仍需通过校园场景标题/上下文筛选、下载安全检查和有效图像解码；最低有效尺寸调整为 320×180，随后按原图像素尺寸、宽高比和文字内容自动裁切/缩放排版。未通过时继续尝试该校其它图片候选，旧活动壁纸不被替换。
- 官方页面 HTML 缓存 1 小时；单个站点超时后进入 30 分钟冷却，避免多校目录造成重复等待。页面请求使用 DNS 固定目标 IP、TLS 正常校验及现有安全 HTTP 限制。
- 大陆网络可达性需以用户实际网络实测为准；检索引擎能索引页面不等于目标设备可以直接访问页面或图片 CDN。


## 985/211 高校官网图片目录

- `Data/key-universities.json` now carries manually searched, verified official homepage URLs and campus-image/gallery page URLs for 985/211 schools. The first search pass checked all 112 entries and added direct image-page sources for 54 schools; 56 official homepages have been verified so far.
- Image pages include official campus scenery galleries, official admissions-site campus photos, official news/communications pages, and official alumni/administrative sub-sites under the university's domain.
- The crawler loads these pages before generic sources and keeps each page associated with its university. Only same-host or official subdomain pages are accepted; external unrelated domains are not allowed.
- The source directory is additive: missing pages remain pending and can be filled in later. Search-result discovery is not equivalent to successful download; every image still passes campus-context, file decoding, minimum-resolution, network safety and local personal-use checks.
- The first search pass intentionally excludes unrelated affiliated-campus content when it cannot be reliably attributed to the main university.


## Steam++ Hosts 模式与并发图片采集（2027-01-01）

- Steam++（Watt Toolkit）Hosts 模式会将被加速域名写入 Windows Hosts 并指向本机反向代理。网络层仅对 Hosts 文件中 Steam++ / Watt Toolkit 标记管理区内的精确域名，允许其解析到回环地址；普通域名仍必须解析到公网地址，重定向逐跳校验，TLS 证书验证不关闭。
- Hosts 代理地址允许条件只作用于连接目标；HTTP 请求仍使用原始 HTTPS 域名、SNI 和证书主机名，代理证书必须由系统信任链正常验证。不会无条件放行 127.0.0.1，也不会接受任意本地或内网目标。
- 自定义 RSS/Atom、JSON 和网站来源按用户排序并发扫描，最多 4 个来源同时请求；会收集所有启用来源的候选，不再在第一个来源返回图片后停止。
- 高校官网、所有启用的自定义来源及 MonoRoll 同时发现候选，图片下载和解码验证最多 4 路并发；成功候选保留在本地缓存，优先级顺序决定当前壁纸采用哪一张。
- 图片分辨率不再固定要求 1200×675 或固定横向比例。低于 320×180 的无效小图仍会跳过；其余图片按原图分辨率、比例及文字长度自适应裁切和文字字号。
- 高校介绍使用“学校概况、办学与发展、高校类别、所在地、官方资料”等百科式分段布局。合并目录时优先保留更完整的简介；只展示已采集到的事实字段，不凭空补写建校年份、院系或排名。
- 主体分割由 GitHub Actions 资源处理工作流预生成；插件端不再携带模型或 ONNX Runtime。主体 PNG 与 Mask 随资源包分发，缺少主体素材时自动回退普通淡化。


## Automated data and subject pipeline

- .github/workflows/collect-university-data.yml scans the 112-school catalogue, collects Baidu Baike and official-site text, and screens official-site references plus openly licensed Wikimedia Commons and Openverse images.
- MonoRoll and undocumented official-site images are retained as personal-use source metadata only; they are never copied into public release archives. The plugin option for personal-use-only sources is off by default.
- .github/workflows/process-subjects.yml creates U²-NetP foreground layers and masks in GitHub Actions. The plugin consumes the precomputed assets and does not package an ONNX model.
- Each university is published as a separate ZIP asset with a SHA-256 digest. The plugin downloads a university package on demand and reuses it until the digest changes.
- Text metadata remains separate from the source image; the plugin animates panel/title/description as independent layers. Windows requires a single final desktop bitmap, so only the rendered output is flattened after the transition; the source photo and metadata remain separate and can be re-rendered without downloading the photo again.

- The settings page exposes the full school introduction in a collapsible section; concise copy remains on the wallpaper, and the original source text stays in the sidecar metadata.
