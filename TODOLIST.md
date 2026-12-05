# IPTV 英文实时中文字幕 — 施工进度 TODOLIST

技术路线（严格基于 `GEMINI实时翻译方案评审.md`）：
`LibVLC 3.x 音频回调 (FL32/48000/2) → NAudio WASAPI 播放 (最高优先级) / 16kHz 单声道转换 → SpeechChunker → Whisper.net (ggml-base.en.bin, CPU) → HTTP 翻译 (单线程 + 1槽位覆盖) → WinForms SubtitleForm (仅简体中文)`

> 外部网络代理提示：如需下载 NuGet 包或模型，可使用 `127.0.0.1:7890`。

---

## 阶段 0：清理历史重型代码与大体积资产
- [x] 删除 `src/IptvDesktop/LiveCaption/`（旧版 Loopback/Ollama/进程版 Whisper）
- [x] 删除 `src/WhisperWorker/`
- [x] 删除 `tests/IptvDesktop.Tests/LiveCaption/`
- [x] 删除 `Models/translation/`、`Models/whisper/`、`Native/`、`OllamaSetup.exe`、`tools/LiveCaption*` 及根目录旧日志/下载脚本
- [x] 清理 `MainForm.cs` 中的旧 `LiveCaptionService` / `WhisperProcessService` / `Ollama` 引用，确认基础工程编译与现有测试通过
- [x] 更新 `scripts/publish.ps1` 与 `Config/`（移除 Ollama/WhisperWorker/Hy-MT3，保留新字幕配置与模型占位）

## 阶段一：接管音频输出
- [x] 新增 `src/IptvDesktop/Config/SubtitleOptions.cs` 与默认 `Config/subtitle.json`
- [x] 新增 `src/IptvDesktop/Audio/AudioBuffer.cs`（线程安全有界浮点环形缓冲，供双缓冲隔离）
- [x] 新增 `src/IptvDesktop/Audio/VlcAudioOutput.cs`：
  - [x] 固定 `SetAudioFormat("FL32", 48000, 2)`
  - [x] 实现 `Play / Pause / Resume / Flush / Drain` 及 `Volume` 回调
  - [x] `ArrayPool` 零阻塞复制、`BufferedWaveProvider` 水位监控（目标 100~200ms，上限 500ms 丢弃积压）
  - [x] NAudio `WasapiOut` 播放与异常/设备不支持 48kHz 内部适配
  - [x] 失败兜底：提示用户并自动重建无回调 `MediaPlayer` 恢复 LibVLC 原生音频输出
- [x] 修改 `src/IptvDesktop/Services/PlayerService.cs` 与 `PlayerPanel.cs`：
  - [x] 接入 `VlcAudioOutput`，支持 `SetPaused(bool)` / `TogglePause()` 及切台/停止/释放安全顺序
- [x] 编译与单元测试验证（`AudioBuffer` 水位/丢旧逻辑 + LibVLC 实流音频回调集成测试 + 现有全量测试）

## 阶段二：音频分流与 16kHz 单声道转换
- [x] 在 `VlcAudioOutput` 中开启识别分支向独立 `AudioBuffer` 投递原始 1.0x PCM
- [x] 新增 `src/IptvDesktop/Audio/AudioResampler.cs`（`48kHz/2ch` → 混单声道 → `WdlResamplingSampleProvider` 16kHz/1ch/Float32）
- [x] 编写 `AudioResamplerTests` 单元测试（长度比例、混音平均值、正弦波频率保留、16kHz Float32 WAV 导出）

## 阶段三：接入 Whisper 英文识别
- [x] 引入 NuGet 包 `Whisper.net` 与 `Whisper.net.Runtime`（CPU 运行时，走 `127.0.0.1:7890`）
- [x] 下载 `ggml-base.en.bin` 到 `Models/ggml-base.en.bin`
- [x] 新增 `src/IptvDesktop/Audio/SpeechChunker.cs`（RMS 20ms 帧检测、`>=1.8s` + `500ms` 静音切分、`8s` 强制切块 + `300ms` 重叠）
- [x] 新增 `src/IptvDesktop/Speech/WhisperService.cs`（单次加载 `base.en`、`Language="en"`、`Translate=false`、`NoContext=true`、噪音与重复过滤）
- [x] 新增 `src/IptvDesktop/Speech/SpeechRecognitionWorker.cs`（有界队列 Max=2 丢最旧、`GenerationId` 校验、结构化日志、阶段二调试 WAV 导出支持）
- [x] 编写 `SpeechChunkerTests`、`WhisperFilterTests` 及真实 TTS 语音端到端 `SpeechPipelineTests`

## 阶段四：接入 HTTP 翻译
- [x] 新增 `src/IptvDesktop/Translation/ITranslator.cs`
- [x] 新增 `src/IptvDesktop/Translation/HttpTranslator.cs`（可配置 Endpoint/ApiKey/Model、固定系统提示词、最近 1 句弱上下文、超时/断网容错）
- [x] 新增 `src/IptvDesktop/Translation/TranslationWorker.cs`（单工作线程 + 容量 1 最新覆盖 + `CancellationToken` 切台取消）
- [x] 编写 `TranslationWorkerTests`（覆盖逻辑、串行执行、错误容错、GenerationId 隔离）

## 阶段五：接入 WinForms 字幕窗口与全链路联调
- [x] 新增 `src/IptvDesktop/Subtitle/SubtitleForm.cs`（置顶、微软雅黑 24px、白/浅黄、黑 70% 半透明、拖动、显示/隐藏、点击穿透 `WS_EX_TRANSPARENT`、`BeginInvoke`、最短 2.5s / 最长 6s、仅简体中文）
- [x] 新增 `src/IptvDesktop/Subtitle/SubtitleCoordinator.cs`（串联全链路与全局 `GenerationId` 隔离）
- [x] 修改 `MainForm.cs` 与新增 `SubtitleSettingsDialog.cs`（支持界面填写 Endpoint/ApiKey/Model、字号、颜色、点击穿透等）
- [x] 编写 `SubtitleCoordinatorTests` 并运行全量测试（102/102 通过）+ 多语种 `en/ja/ko` 支持（`ggml-small.bin` 已下载）
- [x] 基于实流日志完成提速与稳定性优化（自适应底噪切块、`MaxChunkMs=6000`、`SilenceSplitMs=380`、`WhisperThreads=6`、禁止温度回退重试、Ollama 预热、信号量泄漏修复）
- [x] 编写 `walkthrough.md` 总结交付物与验证结果
- [x] 完成 `publish.ps1` 全量单文件打包发布与冒烟验证
