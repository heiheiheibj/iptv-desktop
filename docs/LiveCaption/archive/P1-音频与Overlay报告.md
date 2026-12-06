# P1 音频采集与 Overlay 原型报告

- 日期：2026-12-03
- 状态：**代码与单元测试完成；真实音频采集在本机环境被阻塞**。按用户要求继续推进后续阶段，真实采集与双系统 Overlay 验证放到另一台机器。
- 本机仍为 Windows Server 2019 Build 17763，无默认播放设备。

## 1. 完成内容

### 1.1 依赖

- 在主工程加入 `NAudio 2.2.1`：`dotnet add package NAudio --version 2.2.1` 成功，NuGet 明确报告与项目框架兼容。
- 未引入 Python/ffmpeg/Ollama/云端服务到产品代码。

### 1.2 新增文件

| 文件 | 职责 |
|---|---|
| `src/IptvDesktop/LiveCaption/Audio/AudioChunk.cs` | 16kHz mono float32 音频块 + 单调时钟时间戳 |
| `src/IptvDesktop/LiveCaption/Audio/AudioRingBuffer.cs` | 有界环形缓冲区，溢出丢弃最旧数据并计数 |
| `src/IptvDesktop/LiveCaption/Audio/AudioResampler.cs` | 真正的线性插值重采样（不是改采样率标签） |
| `src/IptvDesktop/LiveCaption/Audio/AudioPipeline.cs` | 声道混合、PCM16/24/32 与 IEEE Float 转 float32、重采样、WAV 证据写出 |
| `src/IptvDesktop/LiveCaption/Audio/AudioCaptureService.cs` | WASAPI Endpoint Loopback；回调线程只复制数据到有界 Channel，后台线程做格式转换 |
| `src/IptvDesktop/LiveCaption/Audio/AudioCaptureFactory.cs` | 采集模式选择；Process Loopback 未查证前明确回退 Endpoint 并提示 |
| `src/IptvDesktop/LiveCaption/UI/SubtitleOverlay.cs` | 透明、置顶、点击穿透的贴附式字幕窗口原型 |
| `tools/LiveCaptionP1Probe/` | 独立 WinForms 原型（支持 `--auto` 8 秒自动采集） |
| `tests/IptvDesktop.Tests/LiveCaption/AudioPipelineTests.cs` | 重采样与环形缓冲区单元测试 |

现有播放相关文件未修改（除 `IptvDesktop.csproj` 增加 NuGet 包）。

## 2. 构建与测试

- `dotnet build iptv.sln -c Release --nologo`：**成功，0 警告 0 错误**。
- `dotnet build tools/LiveCaptionP1Probe/LiveCaptionP1Probe.csproj -c Release --nologo`：**成功，0 警告 0 错误**。
- `dotnet test iptv.sln -c Release --nologo`：**69/69 通过，0 失败**（原 66 + 新增 3）。
- 新增测试覆盖：同率重采样复制语义、异率插值、环形缓冲区溢出丢弃。

## 3. 实际运行记录

运行命令：
```powershell
Start-Process LiveCaptionP1Probe.exe -ArgumentList '--auto'
```

结果：

| 项 | 结果 |
|---|---|
| 进程退出 | 0（8 秒后按设计退出） |
| Overlay 窗口 | 已创建并显示，无异常 |
| WASAPI 采集 | **失败**：`COMException 0x80070490 找不到元素`，来自 `MMDeviceEnumerator.GetDefaultAudioEndpoint` |
| WAV 文件 | `docs/LiveCaption/evidence/P1/capture.wav`，0 字节（无音频端点导致没有数据） |
| 采集块数 | 0 |
| 诊断 JSON | `docs/LiveCaption/evidence/P1/audio_capture.json`（含完整异常堆栈） |
| Overlay 截图 | 本环境未能生成 `overlay.png`，截图路径在代码中已实现，需在可见桌面环境复测 |

结论：采集代码路径已实现并编译通过，但**本机没有默认播放设备**，无法证明“真实 IPTV 音频可稳定采集”。这不是代码异常被掩盖——异常已写入证据 JSON。

## 4. 兼容性处理

- `AudioCaptureFactory.ProcessLoopback` 在 Windows 10 明确回退 Endpoint Loopback 并提示；在 Windows 11 也未调用未查证的原生接口，同样回退并提示，避免“假设支持”。
- Win10 Endpoint Loopback 会混入其他应用声音的限制，需在设置说明中告知用户。
- VLC 音频回调未使用，原播放器声音链路未改。

## 5. 未解决 / 待用户机器验证

1. 真实 IPTV 播放时采集稳定性、是否影响原声音。
2. 设备断开、默认设备切换、采集格式变化、长时间静音。
3. WASAPI Process Loopback（Win11）接口查证与实现。
4. Overlay 在 VLC 全屏、多显示器、125%/150% DPI、分辨率切换下的位置与 z-order。
5. 点击穿透与置顶在真实显卡驱动上的表现。
6. 截图证据缺失（需可见桌面复测）。

## 6. 修改文件清单

- 修改：`src/IptvDesktop/IptvDesktop.csproj`（NAudio 2.2.1）
- 新增：本报告列出的 `LiveCaption/Audio/*`、`LiveCaption/UI/SubtitleOverlay.cs`、P1 探针、P1 测试与证据目录。
