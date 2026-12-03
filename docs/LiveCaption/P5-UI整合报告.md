# P5 UI 整合报告

- 日期：2026-12-03
- 状态：字幕开关、服务启停、频道切换隔离、Overlay 贴附已接入；真机全屏/多显示器/DPI 验证待用户机器完成。

## 1. 修改内容

| 文件 | 修改 |
|---|---|
| `src/IptvDesktop/Controls/PlayerPanel.cs` | 控制栏新增「字幕」按钮（7 列布局）、`CaptionToggleRequested` 事件、`SetCaptionActive()`、`GetVideoScreenBounds()` |
| `src/IptvDesktop/MainForm.cs` | 创建/销毁 `LiveCaptionService`、`SubtitleOverlay`；字幕开关；切台更新 GenerationId；停止播放暂停字幕；100 ms 定时器同步 Overlay 位置；异常状态提示 |

## 2. 行为

- 点击「字幕」：加载 `Config/caption.json`，解析 Whisper/翻译模型与原生库路径；若模型或 `llama-server` 缺失，显示明确错误并保持原播放可用。
- 开启后：独立透明 Overlay 出现在视频底部；字幕从后台线程通过 `BeginInvoke` 更新 UI。
- 切换频道：`_captions.SwitchChannel()` 递增 GenerationId，清空当前字幕与旧任务。
- 停止播放：暂停字幕流水线并清空当前字幕。
- 关闭主程序：`StopCaption()` + 定时器/Overlay 释放，均幂等。

## 3. 验证

- `dotnet build iptv.sln -c Release --nologo`：0 警告 0 错误。
- `dotnet test iptv.sln -c Release --nologo`：**76/76 通过，0 失败**。
- 可见窗口启动 `src/IptvDesktop/bin/Release/net8.0-windows/win-x64/IptvDesktop.exe`：
  - 8 秒后进程仍在运行，未崩溃；
  - 窗口标题：`IPTV 直播选台 v1.12.3 · 片源分类 / 测活 / 播放 · lllwwwycyc@gmail.com`。
- 字幕按钮位于停止按钮左侧，沿用现有控件主题；未改动设计器生成文件。

## 4. 未验证项

1. 字幕按钮在 125%/150% DPI 下的尺寸与点击。
2. VLC 全屏、多显示器、分辨率切换时 Overlay 的 z-order 与位置。
3. 点击穿透与置顶在真实显卡驱动上的表现。
4. 真实字幕显示（需 Hy-MT3 GGUF 与音频端点）。
5. 设置面板只实现了字号、延迟、原文加中文三项（右键「字幕」按钮打开）；字体/颜色/位置/透明度/最大行数仍沿用代码默认值，未做可视化控件。

## 5. 修改文件清单

- 修改：`Controls/PlayerPanel.cs`、`MainForm.cs`
- 新增：本报告
