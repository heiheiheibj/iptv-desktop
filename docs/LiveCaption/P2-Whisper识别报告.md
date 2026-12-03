# P2 Whisper 连续识别报告

- 日期：2026-12-03
- 状态：C# P/Invoke 加载与三语识别实测通过；滚动窗口与去重逻辑已实现并有单元测试；真实 IPTV 连续流仍受本机无音频端点限制。

## 1. 新增文件

| 文件 | 职责 |
|---|---|
| `src/IptvDesktop/LiveCaption/Recognition/RecognitionResult.cs` | 识别结果、语言、时间戳、耗时 |
| `src/IptvDesktop/LiveCaption/Recognition/IWhisperService.cs` | 识别服务抽象 |
| `src/IptvDesktop/LiveCaption/Recognition/WhisperOptions.cs` | 模型、原生库目录、线程、窗口参数 |
| `src/IptvDesktop/LiveCaption/Recognition/WhisperNative.cs` | whisper.cpp 1.9.6 C API P/Invoke，结构体按 `include/whisper.h` 逐字段对齐 |
| `src/IptvDesktop/LiveCaption/Recognition/WhisperService.cs` | 模型常驻加载、并发隔离、语言指定/自动检测、结果解析 |
| `src/IptvDesktop/LiveCaption/Audio/AudioSegmenter.cs` | 6 秒窗口 / 2 秒步进的滚动识别缓冲 |
| `src/IptvDesktop/LiveCaption/Caption/CaptionDeduplicator.cs` | 前缀增长与重叠对齐去重 |
| `tools/LiveCaptionP2Probe/` | C# P/Invoke 实测程序 |
| `tests/IptvDesktop.Tests/LiveCaption/CaptionDeduplicatorTests.cs` | 3 个去重测试 |

## 2. 实测结果

运行：`LiveCaptionP2Probe.exe`（C# 直接 P/Invoke `whisper.dll`，不经过 CLI）。

| 语言 | 检测语言 | 识别文本 | 推理耗时 |
|---|---|---|---:|
| en | en | And so, my fellow Americans, ask not what your country can do for you, ask what you can do for your country. | 105,243 ms |
| ja | ja | 今日、東京では晴れで気温は25度です。新しい駅が開業し、多くの人が利用しました。 | 101,062 ms |
| ko | ko | 오늘 서울은 맑고 기온은 25도입니다. 새로운 지하철역이 개업하여 많은 사람들이 이용했습니다. | 98,342 ms |

模型加载：4,115 ms。证据：`docs/LiveCaption/evidence/P2/whisper_pinvoke.json`。

结论：
1. P/Invoke 结构体布局正确，模型加载/释放/推理/语言检测全部真实可用，不是伪代码。
2. C# 路径单次整段推理比官方 CLI 慢（CLI 59–82 秒，C# 98–105 秒）；原因未完全定位，可能与 `Task.Run` 调度、参数设置和本机负载有关，需在真机复测。无论哪条路径，**CPU 下 11 秒音频需 1 分钟左右，离实时差距很大**。
3. 自动语言识别可用，但 V1 应以用户手动指定频道语言为主，减少不稳定短片段误判。

## 3. 构建与测试

- `dotnet build iptv.sln -c Release --nologo`：0 警告 0 错误。
- `dotnet build tools/LiveCaptionP2Probe/...`：0 警告 0 错误。
- `dotnet test iptv.sln -c Release --nologo`：**72/72 通过，0 失败**（原 66 + P1 3 + P2 3）。

## 4. 时间精度限制

whisper.cpp 本次 P/Invoke 未启用词级时间戳（DTW），当前只取 segment 级 t0/t1（原始单位 10 ms，代码中 ×10 转 ms）。`CaptionDeduplicator` 使用前缀增长 + 有界重叠对齐（最多 80 字符），不是简单 `Contains`；但**没有词级时间戳，稳定前缀判断仍是近似**，必须在 P4/P5 用真实连续节目评估重复率。

## 5. 未解决 / 风险

1. 真实连续音频流无法在本机测试（无 WASAPI 端点）。
2. 滚动窗口 6 秒 / 步进 2 秒是初始参数，尚未在真实 IPTV 节目上调优。
3. CPU 性能不达标：需要 CUDA 机器复测，并准备更小模型/更短窗口/降低并发的降级策略。
4. 长音频的分段去重、语言自动切换抑制尚未实测。
5. `WhisperService` 未接原生 abort callback，取消只在托管侧检查；长时间推理的取消响应需在真机评估。
