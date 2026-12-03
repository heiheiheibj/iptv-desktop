请将本文档作为本项目的正式技术规范。先检查我现有的 IPTV 工程，不要假设项目结构，也不要擅自重构现有播放器。

严格按 P0、P1、P2……的顺序开发。每个阶段必须实际运行、测试并报告结果，通过后再进入下一阶段。

优先保证 Windows 10 2004 和 Windows 11 的兼容性、原有 IPTV 播放不受影响、字幕延迟可控、模型能够完全离线运行。

遇到 API、库版本、系统兼容性或模型格式问题时，先查证再实施，不允许猜测接口或用伪代码冒充已经完成的功能。

现在从第一步：检查现有工程并输出工程适配报告开始。

# IPTV 实时中文字幕功能
## 完整技术需求、架构设计与开发实施规范

**项目名称：** IPTV Live Caption  
**版本：** V1.0  
**开发平台：** Windows 10 2004 及以上、Windows 11  
**开发语言：** C#  
**界面框架：** 沿用现有 IPTV 工程的 WinForms 技术栈  
**核心功能：** 对正在播放的网络电台及 IPTV 节目进行实时语音识别，将英语、日语、韩语翻译成简体中文，并在播放画面上显示中文字幕。

---

# 一、项目背景与目标

## 1.1 现有项目

目前已经有一个 Windows IPTV 播放器，可以正常播放网络电台和 IPTV 视频节目。

播放器已经具备：

- 网络频道管理；
- IPTV 播放；
- LibVLCSharp 播放能力；
- 现有视频及音频播放界面；
- 现有频道切换和播放控制逻辑。

本次开发是在现有播放器基础上增加实时字幕功能，不是重新开发播放器。

## 1.2 本次开发目标

增加一个可选的实时中文字幕功能。

用户开启字幕后，程序自动完成：

1. 获取 IPTV 正在播放的音频。
2. 对音频进行格式转换及语音活动检测。
3. 识别英语、日语、韩语语音。
4. 将识别文本翻译成简体中文。
5. 将中文字幕叠加显示在 IPTV 视频画面上。
6. 用户切换频道、暂停或停止播放时，正确处理字幕任务。
7. 关闭字幕功能后，原 IPTV 播放功能保持正常。

中文语音暂不作为本版本的主要识别目标，但架构应允许以后增加中文直出、其他语种和更多翻译方向。

## 1.3 最终用户使用要求

最终用户：

- 不需要安装 Python；
- 不需要安装 ffmpeg；
- 不需要安装 Ollama；
- 不需要手动配置环境变量；
- 不需要安装额外的语音识别软件；
- 不需要连接云端 API；
- 不需要单独下载模型。

所有程序依赖、原生运行库和模型均由安装包提供。

安装完成后，断网状态下仍能正常进行本地语音识别和翻译。

## 1.4 支持系统

最低支持：

- Windows 10 2004（Build 19041）；
- Windows 10 后续版本；
- Windows 11。

只提供 Windows x64 版本，不考虑 Windows 7、Windows 8、32 位系统。

必须在 Windows 10 2004 和 Windows 11 实机或虚拟机上分别验证，不能只在开发机上测试。

---

# 二、总体技术方案

## 2.1 最终技术选型

| 功能 | 技术 | 用途 |
|---|---|---|
| IPTV 播放 | 现有 LibVLCSharp | 保持现有播放功能 |
| 音频采集 | WASAPI Loopback | 捕获正在播放的音频 |
| Windows 11 进程音频采集 | WASAPI Process Loopback | 尽可能只采集 IPTV 进程声音 |
| 音频处理 | NAudio + 自行实现或经过验证的重采样组件 | 格式转换、声道混合、缓冲 |
| 语音活动检测 | Silero VAD（可选） | 判断语音区间 |
| 语音识别 | whisper.cpp | 本地多语言 ASR |
| ASR 模型 | Whisper large-v3-turbo | 英语、日语、韩语识别 |
| 翻译推理 | llama.cpp | 本地 GGUF 模型推理 |
| 翻译模型 | Tencent Hy-MT3-1.8B GGUF | 外语翻译成简体中文 |
| 字幕管理 | C# | 分句、去重、队列、时间戳 |
| 字幕显示 | WinForms Overlay | 透明字幕窗口 |
| 异步调度 | Task、Channel、CancellationToken | 解耦各处理环节 |

核心原则：

**主播放器继续负责播放，字幕模块负责获取音频、识别、翻译和显示。两者通过明确的接口通信。**

不要为了增加字幕功能而重写现有播放器。

## 2.2 总体数据流

```text
                 现有 IPTV 播放器
                         |
                  LibVLCSharp 播放
                         |
                         v
                 Windows 音频输出
                         |
                         v
                  WASAPI 音频采集
                         |
                         v
                  AudioPipeline
                         |
             格式转换、重采样、VAD
                         |
                         v
                  音频分段缓冲
                         |
                         v
                  Whisper ASR
                         |
                   原文识别结果
                         |
                         v
                  CaptionPipeline
                         |
                语言判断、文本去重
                         |
              +----------+----------+
              |                     |
            中文                 外语
              |                     |
              |                     v
              |                翻译任务队列
              |                     |
              |                     v
              |                 Hy-MT3
              |                     |
              |                     v
              |                 中文字幕
              |                     |
              +----------+----------+
                         |
                         v
                  SubtitleManager
                         |
                         v
                  SubtitleOverlay
                         |
                         v
                    中文字幕显示
```

## 2.3 音频采集兼容策略

这是本项目的重要兼容性要求。

Windows 10 2004 的普通 WASAPI Loopback 和 Windows 11 的 Process Loopback 必须区别处理。

### Windows 10 2004 及后续 Windows 10

默认采用 WASAPI Endpoint Loopback。

使用 NAudio 的 WasapiLoopbackCapture 捕获默认播放设备的混音输出。

限制：

Endpoint Loopback 捕获的是整个播放设备的声音。如果用户同时播放浏览器音频、系统提示音或其他软件声音，这些声音也可能进入 ASR。

程序应在设置中说明这一限制。

### Windows 11

优先评估 WASAPI Process Loopback，只捕获 IPTV 主程序进程及其子进程的音频。

注意：

NAudio 的普通 WasapiLoopbackCapture 不等于 Process Loopback。后者需要通过对应的 Windows 原生接口实现，可以使用 C++ 辅助 DLL 或经过验证的 P/Invoke 封装。

不能假设 Windows 10 2004 也支持 Process Loopback。

### 备用方案

如果 Loopback 在特定设备或驱动上无法正常工作，可以评估 LibVLCSharp 的音频回调方案。

但必须注意：

SetAudioCallbacks 会接管 LibVLC 的音频输出。不能简单设置回调后就假设用户仍能正常听到声音。

如果采用 VLC 音频回调，必须自行处理音频输出，或者设计可靠的音频转发机制。

V1.0 不将 VLC 音频回调作为默认方案。

---

# 三、音频采集与处理模块

## 3.1 AudioCaptureService

负责：

- 启动 WASAPI 采集；
- 停止采集；
- 设备选择；
- 设备断开检测；
- 默认播放设备切换检测；
- 采集错误恢复；
- 向 AudioPipeline 输出原始音频数据。

建议接口：

```csharp
public interface IAudioCaptureService : IDisposable
{
    bool IsCapturing { get; }

    event Action<AudioChunk> AudioReceived;

    Task StartAsync(CancellationToken cancellationToken);

    Task StopAsync(CancellationToken cancellationToken);
}
```

AudioChunk 至少包含：

- 音频数据；
- 采样率；
- 声道数；
- 样本格式；
- 单调时钟采集时间；
- 样本数量。

不要在 WASAPI 回调线程内运行 Whisper 或翻译模型。

回调线程只负责复制数据并快速放入有界缓冲区。

## 3.2 AudioPipeline

负责统一音频格式。

WASAPI 实际采集格式不能预先假定固定。

可能出现：

- 44100Hz；
- 48000Hz；
- 双声道；
- 多声道；
- PCM；
- IEEE Float。

统一处理流程：

```text
WASAPI 原始音频
      |
格式解析
      |
声道混合
      |
重采样
      |
统一浮点格式
      |
VAD
      |
音频缓冲
      |
Whisper
```

Whisper 输入格式：

- 采样率：16000Hz；
- 声道：Mono；
- 样本格式：float32。

注意：16kHz Mono float32 是 Whisper 的输入格式，不是 WASAPI 必须采用的采集格式。

优先直接转换成 float32，避免不必要的 PCM16 与 float32 往返转换。

## 3.3 音频处理要求

必须处理：

1. 不同采样率。
2. 不同声道数量。
3. PCM 与 IEEE Float。
4. 声道混合。
5. 重采样。
6. 音量异常。
7. 削波检测。
8. 长时间静音。
9. 设备断开。
10. 采集格式变化。
11. 缓冲区溢出。

不得通过简单改变采样率标签的方式进行重采样。

必须真正执行采样率转换。

## 3.4 VAD

可以使用 Silero VAD。

VAD 负责判断是否存在语音，减少无意义的 ASR 调用。

但不能把所有静音块简单删除后再拼接音频。

必须保留音频原始时间关系，确保语音分段和字幕时间戳不会错位。

VAD 参数需要实测，不能使用未经验证的固定阈值。

---

# 四、Whisper 语音识别模块

## 4.1 选型

采用 whisper.cpp 原生运行库。

不把 Whisper.net 最新版作为默认依赖，避免与 Windows 10 2004 的运行时兼容性产生冲突。

Whisper.cpp 编译为 Windows x64 原生 DLL，通过 C# P/Invoke 调用。

所有原生 DLL 必须在目标 Windows 系统上实际验证。

## 4.2 模型

正式候选：

Whisper large-v3-turbo 多语言模型。

优先测试：

- Q5 量化版本；
- Q8 量化版本。

不能未经测试直接认定其中一个版本是最终版本。

必须使用真实 IPTV 新闻、访谈和电视节目测试。

测试项目：

- 英语新闻；
- 日语新闻；
- 日语访谈；
- 韩语新闻；
- 韩语访谈；
- 人名和地名；
- 数字和日期；
- 背景音乐；
- 多人交谈；
- 语速较快的节目。

根据识别质量、内存占用、显存占用和实时处理能力确定最终模型。

## 4.3 语言设置

V1.0 支持：

| 语言 | Whisper 语言代码 | 目标输出 |
|---|---|---|
| 英语 | en | 简体中文 |
| 日语 | ja | 简体中文 |
| 韩语 | ko | 简体中文 |

支持两种模式：

- 自动识别语言；
- 用户手动指定频道语言。

手动指定语言时，优先使用用户设置，减少自动语言检测错误。

自动检测只允许在英语、日语、韩语三个候选语言中选择时，需要有明确的置信度或稳定性判断。

不能因为某一短片段检测结果不稳定，就频繁切换识别语言。

## 4.4 Whisper 调用要求

通过 whisper.cpp C API 调用。

建议封装：

```csharp
public interface IWhisperService : IDisposable
{
    Task<RecognitionResult> RecognizeAsync(
        float[] audio,
        int sampleRate,
        string? language,
        CancellationToken cancellationToken);
}
```

实际接口可根据 whisper.cpp 的原生 API 调整。

需要实现：

- 模型加载；
- 模型释放；
- 音频输入；
- 语言指定；
- 自动语言识别；
- 识别结果解析；
- 时间戳获取；
- 超时处理；
- 错误恢复。

禁止每个音频片段都重新加载 Whisper 模型。

模型应在字幕服务启动时加载，并在字幕服务关闭或按资源策略卸载。

## 4.5 滚动窗口识别

Whisper 并不是逐帧输出稳定文本的原生流式 ASR。

必须自行实现滚动窗口识别。

建议初始测试参数：

| 参数 | 初始测试值 |
|---|---:|
| 识别窗口 | 4–8 秒 |
| 识别步进 | 1–2 秒 |
| 窗口重叠 | 结合实际窗口测试 |
| 静音截断 | 由 VAD 判断 |
| 最大连续识别时间 | 可配置 |

以上仅为初始测试参数，不是固定要求。

实现方式：

1. 音频持续写入环形缓冲区。
2. 按步进周期获取识别窗口。
3. 窗口包含一定前后文。
4. 将音频交给 Whisper。
5. 比较相邻窗口识别结果。
6. 找出已经稳定的文本前缀。
7. 对重叠文本进行去重。
8. 将稳定文本提交到 CaptionPipeline。

必须考虑 Whisper 对前面识别内容进行修正的情况。

不能简单地通过字符串 Contains 判断重复。

优先使用：

- 词级时间戳；
- 文本片段对齐；
- 稳定前缀；
- 重叠区域匹配。

根据 whisper.cpp 实际可用的时间戳能力选择实现方式。

如果暂时无法获得可靠的词级时间戳，必须在代码中明确记录时间精度限制。

---

# 五、翻译模块

## 5.1 翻译模型

使用腾讯 Hy-MT3-1.8B GGUF。

正式候选：

Hy-MT3-1.8B-Q4_K_M.gguf。

模型文件约 1.35GB，实际发布时以官方模型文件为准。

使用 llama.cpp 作为本地推理引擎。

不使用 Ollama。

最终用户不需要安装 Ollama。

## 5.2 llama-server 部署

将 llama.cpp Windows x64 运行文件随程序分发。

C# 主程序负责：

- 启动 llama-server.exe；
- 传入模型路径；
- 指定上下文长度；
- 指定线程数；
- 根据设备能力指定 GPU 层数；
- 绑定本机回环地址；
- 等待模型加载；
- 检查健康状态；
- 发送翻译请求；
- 关闭服务；
- 异常时清理子进程。

服务只能监听：

127.0.0.1

不得监听公网地址或局域网地址。

## 5.3 端口管理

不要使用未经检查的固定端口。

建议：

1. 主程序寻找可用端口；
2. 启动 llama-server；
3. 检查服务实际是否成功监听；
4. 如果端口冲突，重新分配；
5. 获取健康状态后才允许翻译。

注意端口检查与服务绑定之间可能存在竞态。

如果当前 llama-server 版本支持端口 0，应优先研究是否可以使用动态端口。

否则采用端口冲突检测、启动失败重试机制。

## 5.4 进程生命周期

必须考虑：

- 主程序正常退出；
- 主程序异常退出；
- 翻译进程异常退出；
- 模型加载失败；
- 服务启动超时；
- 端口被占用；
- HTTP 请求超时；
- 翻译请求失败。

建议使用 Windows Job Object 管理子进程生命周期。

评估 JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE，确保主程序异常退出后可以清理子进程。

禁止只依靠 Process.Kill() 而不处理子进程和相关句柄。

## 5.5 模型 Prompt

必须核对 Hy-MT3 官方模型卡和 GGUF 对应的 Chat Template。

不能未经验证就使用 raw:true 和普通文本 prompt。

模型输入需要明确源语言和目标语言。

建议采用官方模型卡给出的翻译提示结构：

```text
将以下文本翻译为简体中文，注意只需要输出翻译后的结果，不要额外解释：

{source_text}
```

源语言信息应按照模型官方支持的格式提供。

必要时在模型模板中明确：

- Source language；
- Target language；
- 只输出译文；
- 不解释；
- 不添加原文中没有的信息；
- 保留人名、地名、数字、日期等信息。

正式实现前，先通过 llama-server 对英语、日语、韩语分别进行测试。

## 5.6 初始推理参数

Hy-MT3 官方模型推荐参数应作为初始参考：

| 参数 | 初始值 |
|---|---:|
| temperature | 0.7 |
| top_p | 0.6 |
| top_k | 20 |
| repetition_penalty | 1.05 |
| max_tokens | 根据字幕片段设置，初始不超过 256 |

以上是初始参考配置。

不能将官方模型卡中的通用生成长度直接照搬为字幕场景的最大输出长度。

应通过回归测试调整翻译效果和速度。

## 5.7 翻译请求队列

翻译请求必须串行或受控并发。

V1.0 默认并发数为 1。

不要让每个 Whisper 识别片段都直接启动一次独立翻译任务。

先经过 CaptionPipeline 的文本稳定和分段逻辑。

翻译队列必须有界。

如果翻译速度跟不上节目语速：

- 优先处理最新且仍有显示价值的片段；
- 丢弃已过期的旧片段；
- 记录被丢弃的数量；
- 不允许队列无限增长；
- 不得阻塞音频采集和 Whisper 识别。

---

# 六、CaptionPipeline 字幕处理

## 6.1 功能

负责：

- 接收 Whisper 识别结果；
- 文本去重；
- 语言判断；
- 句子合并；
- 片段稳定性判断；
- 翻译队列管理；
- 过期片段清理；
- 频道切换隔离。

## 6.2 分段策略

不要依赖 Whisper 输出标点来决定所有句子边界。

日语、韩语口语经常存在标点缺失或断句不明显的问题。

应结合：

- VAD 静音区间；
- Whisper 识别结果；
- 文本稳定性；
- 最大等待时间；
- 最大字符数；
- 语义完整程度。

初始参数：

| 参数 | 初始测试值 |
|---|---:|
| 目标文本长度 | 1–3 个短句 |
| 最大等待时间 | 1.5 秒 |
| 最大字符数 | 300 |
| 最小提交文本长度 | 根据实际语言测试 |

这些参数应可配置。

不要为了等待完整句子而让字幕无限延迟。

## 6.3 中文处理

如果识别结果是中文：

直接交给 SubtitleManager。

不经过 Hy-MT3。

如果检测结果是英语、日语或韩语：

交给 TranslationService。

## 6.4 字幕数据结构

建议：

```csharp
public sealed class CaptionSegment
{
    public long GenerationId { get; set; }

    public long StartTimestamp { get; set; }

    public long EndTimestamp { get; set; }

    public string SourceLanguage { get; set; } = "";

    public string SourceText { get; set; } = "";

    public string TranslatedText { get; set; } = "";

    public bool IsFinal { get; set; }
}
```

时间戳应使用单调时钟或统一的音频时间基准。

不要直接使用翻译完成时的 DateTime 作为字幕开始时间。

WASAPI Loopback 采集时间并不等于 VLC 媒体时间。

V1.0 可以按音频采集时间进行字幕管理，并提供人工延迟调整。

如果以后需要与节目时间轴精确同步，再增加播放器媒体时钟映射。

## 6.5 GenerationId

这是必须实现的机制。

每次：

- 切换频道；
- 停止播放；
- 重新开始播放；
- 关闭字幕服务；

都应根据实际生命周期更新 GenerationId。

所有识别和翻译任务都带有当前 GenerationId。

任务完成时，如果 GenerationId 已经变化，则直接丢弃结果。

确保旧频道的字幕不会显示在新频道画面上。

---

# 七、SubtitleManager 与字幕显示

## 7.1 Overlay 方案

V1.0 采用独立透明 WinForms Overlay 窗口。

Overlay 与 VLC 视频窗口的位置、尺寸同步。

不修改 VLC 的视频解码和渲染链路。

## 7.2 字幕显示功能

支持：

- 简体中文字幕；
- 原文加中文字幕；
- 字幕开关；
- 字幕字号；
- 字体；
- 字幕颜色；
- 描边；
- 背景透明度；
- 字幕位置；
- 字幕最大行数；
- 字幕显示时间；
- 字幕提前或延迟调整。

默认建议：

- 中文字幕居中；
- 视频底部区域；
- 深色半透明背景；
- 浅色字体；
- 适当描边；
- 最多两行。

具体 UI 风格沿用现有 IPTV 程序。

## 7.3 窗口要求

必须测试：

- 普通窗口；
- 最大化窗口；
- VLC 全屏；
- 多显示器；
- 125% DPI；
- 150% DPI；
- 窗口移动；
- 窗口缩放；
- 显示器分辨率变化；
- 切换全屏和窗口模式；
- 点击穿透；
- 窗口置顶。

WinForms 可评估：

- WS_EX_LAYERED；
- WS_EX_TRANSPARENT；
- TopMost；
- SetWindowPos。

但不能假设这些标志在所有显卡驱动和全屏模式下都能保证正确显示。

需要实测。

V1.0 先实现一种稳定的贴附式 Overlay，不同时开发多套字幕窗口模式。

---

# 八、GPU、CPU 和内存资源管理

## 8.1 统一资源管理

增加：

InferenceResourceManager

负责：

- GPU 可用性检测；
- CPU 模式；
- CUDA 模式；
- Vulkan 模式（可选）；
- 显存占用监控；
- ASR 与翻译推理资源协调；
- 模型加载和卸载策略；
- 资源不足时的降级。

## 8.2 GPU 并发

Whisper、Hy-MT3 和 VLC 视频解码可能同时使用 GPU。

必须避免无控制的推理并发。

V1.0 建议：

- Whisper 与 Hy-MT3 使用独立队列；
- 翻译并发数为 1；
- 通过统一资源管理器协调 GPU 使用；
- 显存不足时允许翻译退回 CPU；
- 记录 ASR、翻译推理耗时；
- 记录队列积压情况。

CPU 兜底不代表一定能实时工作。

必须在最低配置电脑上实际测试。

## 8.3 性能指标

必须记录：

- CPU 使用率；
- 内存使用量；
- GPU 使用率；
- 显存使用量；
- Whisper 推理时间；
- Hy-MT3 推理时间；
- 音频缓冲区长度；
- ASR 队列长度；
- 翻译队列长度；
- 字幕端到端延迟。

---

# 九、项目代码组织

建议在现有工程内新增以下目录。

不要为了本功能重构整个 IPTV 项目。

```text
IPTV/
│
├── Player/
│   ├── MainPlayer.cs
│   └── ChannelManager.cs
│
├── LiveCaption/
│   │
│   ├── Audio/
│   │   ├── AudioCaptureService.cs
│   │   ├── AudioCaptureFactory.cs
│   │   ├── AudioPipeline.cs
│   │   ├── AudioResampler.cs
│   │   ├── AudioSegmenter.cs
│   │   ├── AudioRingBuffer.cs
│   │   └── VadService.cs
│   │
│   ├── Recognition/
│   │   ├── IWhisperService.cs
│   │   ├── WhisperService.cs
│   │   ├── WhisperNative.cs
│   │   └── RecognitionResult.cs
│   │
│   ├── Translation/
│   │   ├── TranslationService.cs
│   │   ├── LlamaServerManager.cs
│   │   ├── TranslationRequest.cs
│   │   └── TranslationResult.cs
│   │
│   ├── Caption/
│   │   ├── CaptionPipeline.cs
│   │   ├── CaptionSegment.cs
│   │   ├── CaptionDeduplicator.cs
│   │   ├── CaptionSentenceBuffer.cs
│   │   └── SubtitleManager.cs
│   │
│   ├── UI/
│   │   ├── SubtitleOverlay.cs
│   │   └── CaptionSettingsControl.cs
│   │
│   ├── Infrastructure/
│   │   ├── InferenceResourceManager.cs
│   │   ├── CaptionDiagnostics.cs
│   │   └── CaptionConfiguration.cs
│   │
│   └── LiveCaptionService.cs
│
├── Native/
│   ├── whisper/
│   └── llama/
│
├── Models/
│   ├── whisper/
│   └── translation/
│
├── Config/
│   └── caption.json
│
└── License/
```

目录结构可按现有工程习惯调整，但模块职责应保持清晰。

---

# 十、配置文件

建议增加 caption.json。

示例：

```json
{
  "Enabled": false,
  "AudioCapture": {
    "Mode": "Auto",
    "PreferredDeviceId": "",
    "SampleRate": 16000,
    "Channels": 1
  },
  "Recognition": {
    "Engine": "WhisperCpp",
    "Model": "large-v3-turbo",
    "LanguageMode": "Auto",
    "AllowedLanguages": [
      "en",
      "ja",
      "ko"
    ],
    "WindowSeconds": 6,
    "StepSeconds": 2
  },
  "Translation": {
    "Engine": "LlamaCpp",
    "Model": "Hy-MT3-1.8B-Q4_K_M",
    "TargetLanguage": "简体中文",
    "MaxTokens": 256,
    "Concurrency": 1
  },
  "Subtitle": {
    "Mode": "ChineseOnly",
    "Position": "Bottom",
    "FontSize": 28,
    "MaxLines": 2,
    "BackgroundOpacity": 0.55,
    "DelayMilliseconds": 0
  }
}
```

配置字段需要根据实际实现校验。

不得把硬件相关的 GPU 层数、线程数和模型路径随意写死在代码里。

---

# 十一、开发阶段及交付要求

必须分阶段实施。

每个阶段完成后，先运行测试，再进入下一阶段。

不要一次性生成全部代码。

## P0：技术验证

目标：确认目标系统能运行模型，硬件能满足实时需求。

工作：

1. 检查现有 IPTV 工程的 .NET 版本、WinForms 版本和 x64 架构。
2. 编译 whisper.cpp Windows x64 CPU 版本。
3. 验证 Windows 10 2004 加载 Whisper 模型。
4. 验证 Windows 11 加载 Whisper 模型。
5. 测试 large-v3-turbo Q5、Q8 版本。
6. 测试 llama.cpp 加载 Hy-MT3 GGUF。
7. 测试英语、日语、韩语翻译。
8. 记录 CPU、GPU、内存、显存和推理时间。
9. 生成第三方组件及许可证清单。

交付：

- 可运行的模型测试程序；
- 三种语言的 ASR 测试结果；
- 三种语言的翻译测试结果；
- 性能记录；
- 模型版本和 SHA-256；
- Windows 10/11 兼容性记录。

通过标准：

Whisper 和 Hy-MT3 在目标系统上都能正常加载并完成推理。

## P1：音频采集与 Overlay 原型

目标：证明能够从真实 IPTV 播放中获取音频，并在视频上显示测试字幕。

工作：

1. 接入 NAudio。
2. 实现 Windows 10 Endpoint Loopback。
3. 实现 Windows 11 Process Loopback（单独模块）。
4. 统一音频格式。
5. 重采样到 16kHz。
6. 转换为 Mono float32。
7. 实现音频环形缓冲区。
8. 保存 WAV。
9. 实现设备断开和重连处理。
10. 创建透明 Overlay 原型。
11. 测试普通窗口和全屏模式。
12. 测试多显示器及高 DPI。

交付：

- 可运行的音频采集测试程序；
- WAV 样本；
- 音频格式及采集日志；
- Overlay 原型；
- 兼容性测试记录。

通过标准：

真实 IPTV 音频可以被稳定采集，且不会影响原有播放声音。

Overlay 能在主要窗口模式下正确显示。

## P2：Whisper 识别

目标：实现连续语音识别。

工作：

1. P/Invoke 封装 whisper.cpp。
2. 模型加载和释放。
3. 音频窗口处理。
4. 滚动识别。
5. 语言识别。
6. 语言手动指定。
7. VAD 辅助分段。
8. 重叠文本去重。
9. 稳定文本判断。
10. 识别时间戳。
11. 错误处理。

交付：

- WhisperService；
- 连续识别测试程序；
- 英语、日语、韩语测试结果；
- 延迟记录；
- 去重测试结果。

通过标准：

持续识别真实节目音频，不出现明显的大量重复文本或持续积压。

## P3：Hy-MT3 翻译

目标：实现稳定的本地翻译。

工作：

1. llama-server 进程管理。
2. 动态端口或可靠的端口冲突重试。
3. 健康检查。
4. 模型加载。
5. Hy-MT3 Prompt。
6. Chat Template 验证。
7. HTTP 翻译接口。
8. 超时和异常恢复。
9. Job Object 进程管理。
10. 翻译队列。
11. 翻译回归测试。

回归测试至少包括：

- 英语新闻；
- 日语新闻；
- 日语访谈；
- 韩语新闻；
- 韩语访谈；
- 人名；
- 地名；
- 数字；
- 日期；
- 金额；
- 专业名词；
- 口语；
- 短句；
- 长句；
- 不完整句子。

交付：

- TranslationService；
- LlamaServerManager；
- 翻译回归测试集；
- 三种语言翻译结果；
- 进程异常恢复测试记录。

## P4：完整字幕流水线

目标：打通音频、ASR、翻译和字幕管理。

工作：

1. CaptionPipeline。
2. CaptionSegment。
3. 文本稳定判断。
4. 中文直出。
5. 外语翻译。
6. 翻译队列。
7. 过期任务丢弃。
8. GenerationId。
9. 时间戳管理。
10. 频道切换清理。
11. 暂停、恢复和停止处理。

交付：

完整实时字幕服务。

通过标准：

连续播放真实 IPTV 节目，可以稳定输出中文字幕。

切换频道后旧字幕不会进入新频道。

## P5：UI 整合

目标：把字幕功能整合进现有 IPTV 播放器。

工作：

1. 字幕开关。
2. 语言设置。
3. 自动语言检测。
4. 原文加中文模式。
5. 字幕位置。
6. 字体设置。
7. 透明度设置。
8. 延迟调整。
9. 全屏同步。
10. 多显示器处理。
11. 错误状态显示。

交付：

可正常使用的 IPTV 字幕功能。

## P6：稳定性与发布

目标：形成可以安装和交付的完整软件。

工作：

1. 连续运行 2 小时。
2. 多次切换频道。
3. 多次开启和关闭字幕。
4. 暂停和恢复。
5. 网络断开和恢复。
6. 模型加载失败。
7. llama-server 异常退出。
8. 音频设备切换。
9. CPU/GPU 回退。
10. 内存增长检测。
11. 安装包制作。
12. SHA-256 校验。
13. 许可证检查。
14. Windows 10 2004 干净环境安装。
15. Windows 11 干净环境安装。
16. 断网运行验证。

交付：

- 完整安装包；
- 模型文件；
- 原生运行库；
- 第三方许可证；
- 安装测试记录；
- 用户使用说明；
- 故障排查说明。

---

# 十二、性能与验收标准

第一版目标：

| 项目 | 验收要求 |
|---|---|
| 支持系统 | Windows 10 2004 及以上、Windows 11 |
| CPU 架构 | x64 |
| 识别语言 | 英语、日语、韩语 |
| 翻译方向 | 三种语言到简体中文 |
| 运行方式 | 本地离线 |
| Python | 不需要 |
| ffmpeg | 不需要 |
| Ollama | 不需要 |
| 云端 API | 不需要 |
| 音频采集 | 不影响原有声音播放 |
| 字幕延迟 | 普通连续讲话场景目标 5–10 秒 |
| 频道切换 | 旧字幕不得混入新频道 |
| 连续运行 | 2 小时无明显内存持续增长 |
| 安装 | 模型和依赖全部随安装包提供 |
| 断网 | 模型加载完成后可正常使用 |

延迟必须分段统计：

1. 音频采集至 ASR 提交；
2. ASR 推理；
3. 文本稳定等待；
4. 翻译推理；
5. UI 渲染。

不要只记录最终总延迟。

5–10 秒是目标值，不是未经测试的性能承诺。

---

# 十三、日志和诊断

增加独立字幕日志。

建议记录：

- 字幕服务启动和停止；
- 音频设备信息；
- WASAPI 采集格式；
- 音频丢帧；
- VAD 判断；
- Whisper 模型加载时间；
- Whisper 推理时间；
- ASR 识别结果；
- 语言检测结果；
- 翻译请求；
- 翻译耗时；
- 翻译错误；
- llama-server 进程状态；
- 显存和内存使用；
- 字幕队列长度；
- 字幕丢弃数量；
- 频道 GenerationId。

日志需要支持 Debug、Info、Warning、Error 等级。

不要在正常 UI 中显示大量技术日志。

增加一个可供开发人员使用的诊断界面。

---

# 十四、第三方组件和许可证

所有随安装包分发的组件都必须建立清单。

至少检查：

| 组件 | 检查内容 |
|---|---|
| NAudio | 代码许可证及依赖 |
| whisper.cpp | MIT 许可证及依赖 |
| Whisper 模型 | 模型许可证 |
| llama.cpp | MIT 许可证及依赖 |
| Hy-MT3 | 模型许可证 |
| Silero VAD | 代码与模型许可证 |
| VC++ Runtime | 微软再分发条件 |
| CUDA | NVIDIA 再分发条件 |
| 其他原生 DLL | 对应许可证和版权声明 |

必须区分代码许可证和模型许可证。

不能因为推理引擎使用 MIT 许可证，就认为模型也自动适用 MIT 许可证。

随安装包提供 License 目录。

发布前逐项核对许可证文本、版权声明及分发要求。

---

# 十五、开发过程中的强制要求

这是给 AI 开发代理的执行约束。

1. 开始前先读取现有工程全部相关文件，了解项目结构。
2. 先确认 .NET 版本、WinForms 版本、LibVLCSharp 版本和目标框架。
3. 不得擅自升级现有工程的主要框架。
4. 不得重写现有 IPTV 播放功能。
5. 不得改变原有频道管理和播放逻辑，除非确有必要并经过说明。
6. 新增功能尽量独立在 LiveCaption 模块内。
7. 不得引入 Python。
8. 不得依赖 ffmpeg。
9. 不得依赖 Ollama。
10. 不得依赖任何云端语音识别或翻译服务。
11. 不得把模型路径、设备 ID、端口等关键配置随意硬编码。
12. 不得在音频采集回调线程内运行耗时推理。
13. 不得在 UI 线程内运行 Whisper 或 Hy-MT3。
14. 所有后台任务必须支持 CancellationToken。
15. 频道切换必须取消或隔离旧任务。
16. 所有 Channel 队列必须设置容量和溢出策略。
17. 所有原生资源必须正确释放。
18. 所有异常必须有日志和用户可理解的错误提示。
19. 所有模型必须在正式交付前验证 SHA-256。
20. 不得声称某项功能已经通过测试，除非实际运行并取得测试结果。

每个阶段完成后：

- 提供修改文件清单；
- 提供新增文件清单；
- 说明技术实现；
- 说明运行方式；
- 提供测试结果；
- 列出尚未解决的问题；
- 等待阶段验收后再进入下一阶段。

如果发现方案中的技术接口与当前库版本不兼容，应先查证并提出调整理由，不要自行猜测 API。

---

# 十六、开始执行的第一条指令

现在不要直接编写全部功能。

请先执行以下工作：

**第一步：检查现有 IPTV 工程。**

确认：

- 项目目录；
- 解决方案结构；
- .NET 版本；
- WinForms 版本；
- LibVLCSharp 版本；
- 当前播放窗口和视频控件；
- 频道切换实现；
- 当前音频输出方式；
- 项目是否已经使用 NAudio；
- x64 发布方式；
- 现有安装包制作方式。

**第二步：输出工程适配报告。**

报告应包含：

1. 现有工程结构；
2. 哪些文件需要修改；
3. 哪些模块可以完全独立新增；
4. 当前技术栈与本方案的兼容性；
5. 需要增加的 NuGet 包；
6. 需要编译的原生 DLL；
7. Windows 10 2004 和 Windows 11 的差异；
8. 预计模型及安装包体积；
9. 尚需验证的技术风险。

**第三步：只实施 P0 技术验证工程。**

不要提前开发完整字幕 UI。

P0 通过后再进入 P1。

**最终目标：在现有 IPTV 播放器中，可靠地增加英语、日语、韩语实时中文字幕功能，不破坏原有播放体验，并能够作为独立功能随 IPTV 安装包交付。**