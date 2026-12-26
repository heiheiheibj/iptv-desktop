# 实时 AI 字幕与翻译架构说明

> 历史原型验证阶段报告（2026-12-03 Loopback/子进程方案时期）已归档至 [`archive/`](./archive/)；以下为当前线上实现架构。

## 整体链路

```
LibVLC 3.x 音频回调 (S16N 48kHz 2ch, 带 pts)
  ├──▶ [播放分支] PtsSyncWaveProvider (libvlc_clock() + WASAPI GetPosition 对齐) ──▶ NAudio WasapiOut
  └──▶ [识别分支] AudioBuffer (1.0x 未缩放环形缓冲)
          └──▶ AudioResampler (48kHz 2ch -> 16kHz Mono Float32)
                  └──▶ SpeechChunker (自适应底噪 RMS 能量切句 + 流式草稿)
                          └──▶ WhisperService (Whisper.net CPU / Vulkan GPU, en/ja/ko/yue)
                                  └──▶ TranslationWorker (单工作线程 + 1槽位覆盖)
                                          └──▶ HttpTranslator (OpenAI 兼容 / Ollama SSE 流式)
                                                  └──▶ SubtitleForm (置顶/透明/点击穿透字幕窗)
```

## 关键模块说明

- **音画同步音频输出**：[`src/IptvDesktop/Audio/VlcAudioOutput.cs`](../../src/IptvDesktop/Audio/VlcAudioOutput.cs)
  - 接管 LibVLC `libamem` 回调后，基于 `libvlc_clock()` 与 `WasapiOut.GetPosition()` 实时计算下游硬件缓冲延迟并对齐 `pts`，避免预解码超前丢帧导致音画错位；支持非 48kHz 声卡重采样适配与 `±0.5%` 平滑漂移收敛。
- **配置架构与版本迁移**：[`src/IptvDesktop/Config/SubtitleOptions.cs`](../../src/IptvDesktop/Config/SubtitleOptions.cs)
  - 带 `SchemaVersion` 增量迁移：升级版本时仅补充新调优默认值，完整保留用户本地已设置的 Endpoint、Model、语种与显示选项。
- **Ollama 新手引导**：选择 Ollama 协议时自动填入 `http://127.0.0.1:11434` 与 `hy-mt3:latest`。保存设置或首次开启字幕会检查服务状态。缺少 Ollama 时可以在程序内下载并启动安装程序，服务启动后继续检查并拉取翻译模型。
- **翻译错误透传与隐私日志**：[`HttpTranslator.cs`](../../src/IptvDesktop/Translation/HttpTranslator.cs)、[`TranslationWorker.cs`](../../src/IptvDesktop/Translation/TranslationWorker.cs)、[`AppLog.cs`](../../src/IptvDesktop/Services/AppLog.cs)
  - 翻译接口缺失配置、鉴权失败（401/403）、模型不存在（404）、超时或服务未启动会节流推送到字幕窗与状态栏；`Info` 日志默认只记录耗时与字符长度，不落盘原文/译文内容。
- **应用内增量更新**：[`src/IptvDesktop/Services/UpdateService.cs`](../../src/IptvDesktop/Services/UpdateService.cs)
  - 基于 GitHub Releases（支持 API 限流自动降级重定向探测）仅下载小体积 Patch 包（主程序与轻量资源），保留模型与本地缓存原位重启升级。
