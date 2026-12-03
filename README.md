# IPTV 直播选台（Windows）

一个纯 Windows 桌面的 IPTV 直播选台工具。它以 `https://iptv-org.github.io/iptv/index.m3u` 为唯一片源入口，负责解析、分类、搜索、并发测活与内嵌播放。

## 功能

- 内置 `index.m3u` 片源随程序分发，启动时直接读取本地频道列表，**无需联网下载片源**；点击「更新片源」才联网拉最新版。
- 解析 `tvg-id`、`tvg-logo`、`group-title`、`http-user-agent`、`http-referrer` 与 `#EXTVLCOPT`。
- 按 **国家 / 地区 + 分类 + 语言 + 关键字** 四维组合筛选；支持搜索防抖与虚拟列表。
- 多线程并发测活（默认 16，可调 4~64），显示在线状态、HTTP 状态与延迟，支持随时取消。
- HEAD 优先、Range GET 回退；结果写入本地缓存，可只看在线、按延迟排序。
- 双机双击频道（或按 Enter）即在内嵌 VLC 窗口播放；请求头透传给 VLC。
- 记忆上次关闭时的窗口位置与大小（显示器不在时自动回退默认居中）。
- 运行日志写入 `%LOCALAPPDATA%\IptvDesktop\v1\logs\`（保留最近 5 天），全局异常/片源失败/测活异常均有现场可查。
- 片源与测活结果本地缓存，断网时仍可浏览上次目录。
- 输出人类可读的分类统计摘要（工具栏「分类统计」），统计卡片可点击直接回填筛选；弹窗内附片源变更历史。
- 播放时异步读取片源提供的 XMLTV 节目单（gzip 支持，30 分钟缓存），控制栏显示当前/下一节目，悬停查看简介。
- 收藏导入/导出（右键「收藏」按钮），片源变更历史最多保留 60 次。

## 技术选型

- C# 12 + WinForms，`net8.0-windows`。
- `dotnet publish` 自包含单文件发布：最终用户**无需安装 .NET 运行时**。
- LibVLCSharp + LibVLCSharp.WinForms 内嵌播放；VLC 运行库作为 `vlc/` 文件夹随程序发布。
- 数据缓存：`System.Text.Json`，位于 `%LOCALAPPDATA%\IptvDesktop\v1\`。

未选 MAUI（只做 Windows，跨端抽象多余）；未选 Go（Windows 原生 UI 与播放器嵌入生态不如 WinForms 成熟）。

可选实时中文字幕功能见 `docs/LiveCaption/用户使用说明.md`：播放器控制栏「字幕」按钮开启，英/日/韩语音经本地 Whisper + Hy-MT3 翻译为简体中文；关闭字幕后原播放不受影响。

## 构建与发布

前置条件：.NET 8 SDK（可编译 net8.0-windows 目标）。

```powershell
# 构建
dotnet build iptv.sln -c Release

# 测试
dotnet test iptv.sln -c Release

# 发布（自包含单文件 + VLC 运行库）
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
```

发布目录：`publish\app\`。其中 `IptvDesktop.exe` 为单文件程序，同目录 `vlc\` 为便携 VLC 运行库。
复制整个 `publish\app` 文件夹给用户即可运行，无需安装 .NET 或 VLC。

### 准备 VLC 运行库

`scripts\publish.ps1` 会自动处理：若 `vendor\vlc\libvlc.dll` 不存在，但存在 `vendor\vlc-3.0.24-win64.zip`，则用 7-Zip 解压到 `vendor\vlc\`。

也可手动准备：

```powershell
# 下载（镜像站，官方站会跳转）
Invoke-WebRequest -Uri 'https://free.nchc.org.tw/vlc/vlc/3.0.24/win64/vlc-3.0.24-win64.zip' -OutFile 'vendor\vlc-3.0.24-win64.zip'
& 'C:\Program Files\7-Zip\7z.exe' x 'vendor\vlc-3.0.24-win64.zip' -o'vendor\vlc' -y
```

程序启动时会优先从 `vlc\` 加载 `libvlc.dll`；找不到时回退到系统已安装的 VLC。

## 运行与使用

1. 双击 `publish\app\IptvDesktop.exe`。
2. 首次启动从程序目录 `data\index.m3u` 读取频道（无需联网），状态栏显示频道总数；首次引导会问是否立即扫描这些频道的在线状态。需要最新版时点「更新片源」联网拉取。
3. 左侧筛选：搜索框支持频道名、国家、分类、语言、URL；勾选国家/分类/语言可组合过滤。
4. 顶部工具栏：
   - 更新电视台：重新拉取片源 URL，新增频道加入、失效频道删除，并重写本地 catalog.json。
   - 开始检测 / 停止检测：**扫描全部频道，不受当前筛选影响**；检测顺序为中国大陆 → 中国香港 → 中国台湾 → 中国澳门 → 其它国家，中国频道的结果先出来。普通点击只测过期/未检测频道（6 小时 TTL），`Shift + 点击`强制全部重测（不受 TTL 限制）。固定使用 16 路并发 / 6 秒超时（对机器影响很小，见下）。结果自动保存；之后仅在双击频道或再次检测时更新状态。
   - 分类统计：弹出统计摘要，点击国家/分类/语言卡片直接回填筛选；弹窗内附片源变更历史。
5. 中间列表双击频道即可在下方播放（同时只复检该频道状态）；右键可播放、加入/取消收藏、查看频道详情（含 EPG 当日节目单）、复制播放地址、复制频道名、用浏览器打开。播放时控制栏显示当前/下一节目，同一 EPG 地址并发换台只拉取一次。
6. 工具栏「收藏」切换只看收藏频道（收藏状态保存在 `favorites.json`）；右键「收藏」可导入/导出/清空/一键收藏当前列表；「最近」切换只看最近观看（保存在 `recent.json`，最多 50 条）；「导出」把当前列表导出为 M3U 播放列表（保留 http-user-agent / http-referrer 请求头）。
7. 只看在线 / 按延迟排序在左侧筛选面板底部。筛选勾选在片源更新后会保留。
8. 快捷键：`Ctrl+F` 聚焦搜索、`F5` 更新片源、`Enter` 播放选中频道、`PgUp/PgDn` 换台（常规窗口与全屏均生效，输入框内不拦截）；`Alt+Enter` 切换全屏；全屏下 `↑/↓` 音量、`M` 静音、`Backspace` 停止播放、`ESC` 退出全屏（`Ctrl+Enter` 不会误触发全屏按钮）。工具栏按钮支持 Tab 聚焦 + Enter/Space 激活，音量滑块支持方向键（Shift 加速 10）。
9. 列表默认最多显示 5000 条（状态栏会提示是否截断）；用搜索或筛选缩小范围即可定位其它频道。

## 换肤

工具栏「皮肤」按钮提供 **亮色 / 暗色 / 纯黑** 三套内置主题，以及程序目录 `themes\*.json` 中的自定义主题。选中后写入设置并**立即生效**（全窗体实时重绘，无需重启）。

- 自定义主题：复制 `themes\示例主题.json` 改名，用 `#RRGGBB`（或 `#AARRGGBB`）填写颜色；未填写的字段自动沿用亮色主题；写坏的文件会静默忽略
- 图片皮肤：主题 JSON 的 `backgroundImage` 填 `themes` 目录下的图片文件名，图片会出现在播放器待机画面（自动叠加深色蒙版保证文字可读）。WinForms 的列表等实底控件无法透出背景图，所以只在待机画面呈现
- 播放器区域保持深色影院风，不随皮肤变化
- 主题偏好与音量一起保存在 `%LOCALAPPDATA%\IptvDesktop\v1\settings.json`

## 缓存位置

`%LOCALAPPDATA%\IptvDesktop\v1\`

- `catalog.json`：频道目录。
- `catalog-summary.txt`：人类可读分类统计。
- `checks.json`：测活结果（含在线状态、HTTP 码、延迟、检测时间）。
- `recent.json`：最近观看（含标题与时间戳，向后兼容旧版仅 key 的格式）。
- `favorites.json`：收藏频道；`catalog-history.json`：片源变更历史。
- `logs\app-yyyyMMdd.log`：运行日志（环形保留 5 个文件）。
- `logos\`：台标图片，按 URL 哈希命名，下载一次后长期复用（超过 64px 的会缩成 64px PNG 落盘）。
- `ui-paint-errors.log`：界面绘制兜底日志（正常情况下为空）。

`更新电视台` 会重新拉取片源 URL：新增频道加入、失效频道删除，重写本地 catalog.json，并清理已移除频道的检测缓存。
台标在目录载入或 `更新电视台` 后自动后台缓存（并发 8，已缓存的跳过）；平时浏览时看到的台标也会自动保存，下次不再联网获取。

删除该目录即可清空缓存。

## 断网与异常降级

- 启动立即显示加载占位；有本地缓存时秒开目录，并明确标注「当前离线，显示缓存目录」。
- 无缓存且离线或拉取超时时，列表显示失败原因与「重新加载片源」按钮，不弹模态错误框；网络恢复后自动重试一次。
- 片源拉取上限 12 秒；失败只回退缓存，空目录不会写回 `catalog.json`。
- 断网会取消正在进行的测活与台标缓存等待；已完成的测活结果仍会保存，取消的台标不会被误记为 7 天死链（底层已开始的下载会自行完成，不会重复发起）。
- 缓存目录不可写时自动降级到系统临时目录，不影响启动和浏览。

## 关于并发数（固定 16 路）

测活几乎全是网络等待（HTTP HEAD / GET），不占 CPU：16 路并发只同时开 16 个 HTTP 连接，内存占用可忽略，普通机器毫无压力。即使提到 32 / 64 路，本机负载也很轻——瓶颈不在你的电脑，而在**被测的直播服务器**：并发太高容易被对方限流或封 IP，反而导致更多超时误判。全目录约 11,000 个频道，16 路跑完一轮大约 2～5 分钟（取决于上游响应速度），所以固定 16 是速度与友好的折中。

## 已知边界

- EPG 依赖片源提供的 `x-tvg-url` 且格式为 XMLTV；无节目单或频道 id 不匹配时控制栏自动省略节目信息，不影响播放。
- 列表上限 5000 条（性能取舍）；导出 M3U 与 PgUp/PgDn 换台均只覆盖当前筛选结果的前 5000 条。
- 片源没有 `tvg-country` / `tvg-language` 字段时，国家由 `tvg-id` 后缀推断，语言由显式字段、名称关键词或国家常用语言推断；不确定时归入「其他」，不杜撰精确来源。
- 片源为公开直播频道集合，节目可用性取决于上游；本软件不缓存或分发媒体内容。

## 验收

```powershell
dotnet test iptv.sln -c Release
powershell -ExecutionPolicy Bypass -File scripts\smoke-test.ps1
```
