# IPTV 直播选台（Windows）

一个纯 Windows 桌面的 IPTV 直播选台工具。它以 `https://iptv-org.github.io/iptv/index.m3u` 为唯一片源入口，负责解析、分类、搜索、并发测活与内嵌播放。

## 功能

- 拉取并解析 `index.m3u`，识别 `tvg-id`、`tvg-logo`、`group-title`、`http-user-agent`、`http-referrer` 与 `#EXTVLCOPT`。
- 按 **国家 / 地区 + 分类 + 语言 + 关键字** 四维组合筛选；支持搜索防抖与虚拟列表。
- 多线程并发测活（默认 16，可调 4~64），显示在线状态、HTTP 状态与延迟，支持随时取消。
- HEAD 优先、Range GET 回退；结果写入本地缓存，可只看在线、按延迟排序。
- 双机双击频道即在内嵌 VLC 窗口播放；请求头透传给 VLC。
- 片源与测活结果本地缓存，断网时仍可浏览上次目录。
- 输出人类可读的分类统计摘要（工具栏「分类统计」）。

## 技术选型

- C# 12 + WinForms，`net8.0-windows`。
- `dotnet publish` 自包含单文件发布：最终用户**无需安装 .NET 运行时**。
- LibVLCSharp + LibVLCSharp.WinForms 内嵌播放；VLC 运行库作为 `vlc/` 文件夹随程序发布。
- 数据缓存：`System.Text.Json`，位于 `%LOCALAPPDATA%\IptvDesktop\v1\`。

未选 MAUI（只做 Windows，跨端抽象多余）；未选 Go（Windows 原生 UI 与播放器嵌入生态不如 WinForms 成熟）。

## 构建与发布

前置条件：.NET 8 SDK（本机已装 9.0.305，可编译 net8.0-windows 目标）。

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
2. 首次启动自动拉取片源，状态栏显示频道总数。
3. 左侧筛选：搜索框支持频道名、国家、分类、语言、URL；勾选国家/分类/语言可组合过滤。
4. 顶部工具栏：
   - 更新电视台：重新拉取片源 URL，新增频道加入、失效频道删除，并重写本地 catalog.json。
   - 开始检测 / 停止检测：对当前筛选结果并发测活；可设置并发数与超时秒数。
   - 分类统计：弹出统计摘要，并提示完整文件路径。
5. 中间列表双击频道即可在下方播放；右键可复制播放地址、复制频道名、用浏览器打开。
6. 只看在线 / 按延迟排序在左侧筛选面板底部。

## 缓存位置

`%LOCALAPPDATA%\IptvDesktop\v1\`

- `catalog.json`：频道目录。
- `catalog-summary.txt`：人类可读分类统计。
- `checks.json`：测活结果。
- `logos\`：台标图片，按 URL 哈希命名，下载一次后长期复用。

`更新电视台` 会重新拉取片源 URL：新增频道加入、失效频道删除，重写本地 catalog.json，并清理已移除频道的检测缓存。
台标在目录载入或 `更新电视台` 后自动后台缓存（并发 8，已缓存的跳过）；平时浏览时看到的台标也会自动保存，下次不再联网获取。

删除该目录即可清空缓存。

## 已知边界

- 本期不实现 EPG 节目单，仅记录片源提供的 `x-tvg-url`。
- 片源没有 `tvg-country` / `tvg-language` 字段时，国家由 `tvg-id` 后缀推断，语言由显式字段、名称关键词或国家常用语言推断；不确定时归入「其他」，不杜撰精确来源。
- 片源为公开直播频道集合，节目可用性取决于上游；本软件不缓存或分发媒体内容。

## 验收

```powershell
dotnet test iptv.sln -c Release
powershell -ExecutionPolicy Bypass -File scripts\smoke-test.ps1
```
