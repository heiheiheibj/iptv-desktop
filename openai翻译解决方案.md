下面这份可以直接交给另一个 AI 作为开发任务书。我把技术路线固定下来，尽量避免 AI 自行增加不必要的依赖或改变播放器架构。

本方案采用：

**LibVLC 3.x 音频回调 → NAudio WASAPI 播放 → Whisper 英文识别 → HTTP 翻译 → WinForms 中文字幕。**

核心原则是：网络流只由 LibVLC 打开一次，音频解码后分流，播放和识别共用同一份 PCM 数据。

另外有一个工程细节必须明确：LibVLC 音频回调接管输出后，NAudio 必须承担实际播放工作；不能再让 LibVLC 同时向系统声卡输出，否则可能出现双重播放。

# **.NET 8 网络播放器英文实时中文字幕功能开发方案**

可交付开发任务书

## **一、项目目标**

在现有 Windows .NET 8 WinForms 网络播放器中增加实时英文语音转简体中文字幕功能。

现有播放器：

- 使用 LibVLCSharp 3.x。
- 从 M3U 文件读取网络视频、网络电台地址。
- LibVLC 负责网络连接、解复用、音视频解码。
- 播放器已有正常播放、暂停、停止、切台功能。

新增功能要求：

1. 只识别英文语音。
2. 只显示简体中文字幕，不显示英文原文。
3. 视频和电台均可使用。
4. 播放器原有画面正常显示。
5. 声音正常从电脑扬声器或耳机输出。
6. 尽可能保持原始播放音质。
7. 网络流只能连接一次，禁止为了字幕再次打开 URL。
8. 识别和翻译不能阻塞 UI、LibVLC 解码或音频播放线程。
9. 支持切台、暂停、停止和关闭播放器。
10. 识别失败或翻译失败不能影响正常播放。

## **二、技术选型**

| 功能         | 固定选型                  |
| ---------- | --------------------- |
| 开发框架       | .NET 8                |
| UI         | WinForms              |
| 播放引擎       | LibVLCSharp 3.x       |
| 音频回放       | NAudio                |
| 音频识别       | whisper.cpp           |
| 英文模型       | ggml-base.en.bin      |
| 翻译         | HTTP API              |
| 音频格式       | Float32，原始采样率、原始声道数   |
| Whisper 输入 | PCM 16kHz，单声道，Float32 |
| 字幕         | 独立 WinForms 窗口        |

不使用：

- FFmpeg 二次解码网络流。
- 第二个 LibVLC 实例。
- 第二次网络连接。
- Hy-MT3 本地大模型。
- llama-server。
- GPU 推理。
- 系统级录音设备采集。
- 不必要的复杂消息队列。

**注意：** NAudio 只负责声音输出和必要的音频格式转换，不负责重新连接网络流。

## **三、整体程序架构**

建议只增加一个音频处理模块和一个字幕处理模块，不要把整个播放器重构。

**M3U 网络地址**

唯一网络数据来源

**LibVLC MediaPlayer**

网络连接、解复用、视频解码、音频解码

**LibVLC Audio Callbacks**

统一音频出口，不再使用 LibVLC 默认声卡输出

**播放分支**

NAudio BufferedWaveProvider

WASAPI

扬声器 / 耳机

**字幕分支**

16kHz 单声道转换

Whisper base.en

HTTP 翻译

简体中文字幕

两个分支必须相互独立。

播放分支优先级最高，字幕处理可以丢弃过期音频或字幕任务，但绝不能影响播放。

## **四、LibVLC 音频输出实现**

这是整个项目最关键的部分。

### **4.1 使用 LibVLC 音频回调**

通过 LibVLC 的音频回调接管音频输出：

```
mediaPlayer.SetAudioFormat(
    "FL32",
    sampleRate,
    channels
);

mediaPlayer.SetAudioCallbacks(
    PlayCallback,
    PauseCallback,
    ResumeCallback,
    FlushCallback,
    DrainCallback
);
```

要求：

- 使用 Float32 PCM。
- 优先保持 LibVLC 提供的原始采样率和声道数。
- 不要固定设置成 16kHz 单声道。
- 不要在音频回调内进行重采样。
- 不要在音频回调内调用 Whisper。
- 不要在音频回调内进行 HTTP 请求。
- 不要在音频回调内执行 UI 更新。

注意：上面的代码是接口示意，实际必须根据 LibVLCSharp 3.x 的具体 API 签名实现，不能直接假设回调参数类型。

### **4.2 音频回调工作内容**

每次 LibVLC 提供一段音频：

1. 取得 PCM 数据。
2. 将数据复制到播放缓冲区。
3. 将同一份 PCM 数据复制或写入字幕识别缓冲区。
4. 立即返回。

回调线程不得等待其他线程完成工作。

**必须使用两个独立缓冲区，不能让播放线程和识别线程共同读写同一块可变内存。**

### **4.3 音频格式转换**

LibVLC 输出格式由实际播放音频决定，例如：

- 44100Hz / 双声道。
- 48000Hz / 双声道。
- 48000Hz / 单声道。

NAudio 播放端需要根据实际声卡支持的格式进行转换。

Whisper 识别端统一转换为：

| 参数   | 数值      |
| ---- | ------- |
| 采样率  | 16000Hz |
| 声道   | 1       |
| 格式   | Float32 |
| 声音数据 | PCM     |

重采样及声道混合只能在字幕分支进行，不能改变播放分支的数据。

**不要把采样率简单改成 16000Hz 就当作完成重采样。必须使用真正的重采样算法。**

### **4.4 NAudio 播放**

采用：

- `BufferedWaveProvider`
- `WasapiOut`

配置要求：

- 缓冲区保持适当大小，避免音频断续。
- 开启缓冲区溢出保护。
- 播放缓冲区不得因为字幕识别速度慢而积压。
- 缓冲区溢出时优先保证播放连续性。
- 处理暂停、恢复、停止和音频格式变化。

播放分支不能采用容量为 1 的覆盖队列，因为音频数据不能像字幕任务一样随意丢弃。

### **4.5 LibVLC 时钟与音频同步**

LibVLC 原来的音频输出被接管后，必须自行处理音频缓冲和播放时钟。

要求：

- 不要无限制地将 PCM 填入 NAudio 缓冲区。
- 设置合理的播放缓冲目标。
- 对缓冲区水位进行监控。
- 避免播放越来越慢、音画不同步。
- 对暂停、Flush、切台等操作正确清理缓冲区。

视频仍由 LibVLC 渲染，但需要实际测试音画同步。不能假设仅仅把 PCM 送进 WASAPI 就自动保留原有同步机制。

## **五、音频分流与线程设计**

只需要三个后台工作线程：

| 线程           | 工作内容           |
| ------------ | -------------- |
| 音频回调线程       | 复制 PCM，写入两个缓冲区 |
| Whisper 工作线程 | 音频切分、英文识别      |
| 翻译工作线程       | HTTP 翻译、提交中文字幕 |

NAudio 自身负责音频设备输出，不需要额外建立播放工作线程。

### **5.1 播放缓冲区**

建议初始参数：

- 目标缓冲：100～200ms。
- 缓冲上限：500ms。
- 缓冲满时不能阻塞 LibVLC 回调。
- 必须记录溢出次数。
- 缓冲数据不足时避免异常退出。

具体数值以实际播放测试为准。

### **5.2 识别缓冲区**

字幕分支可以使用有界队列。

建议：

- 音频切块长度：3～6 秒。
- 静音判断：连续 500ms。
- 最长音频块：8 秒。
- 块与块之间保留约 300ms 重叠。
- 太短的音频块不送 Whisper。
- 识别队列最多保留 2 个待处理音频块。

当识别速度跟不上实时播放时，丢弃最旧的待处理音频块，避免字幕越来越落后。

### **5.3 音频切分**

使用简单 RMS 能量检测即可，不需要单独安装 VAD 模型。

基本流程：

1. 计算每个音频帧的 RMS。
2. 判断是否有语音活动。
3. 语音持续积累。
4. 检测到约 500ms 静音后切块。
5. 如果持续说话超过 8 秒，强制切块。
6. 将音频块送入 Whisper。

阈值不要写死为一个适用于所有频道的绝对值。应提供配置项，并允许根据实际音频调整。

## **六、Whisper 英文识别**

### **6.1 模型选择**

[Whisper – DPHN](https://images.openai.com/static-rsc-4/7dsK_Jh4BBdMLS6-5AjqkGJ2Wlfuc9FRGY4KZ_HnYlYzMiWgPrHOcPG_4Q15bwPjkBHIg7QvtqvKQiOIsmpl4JHyHu74ENna6XY9dCBsAuPtfgW3fADc9B4NJ6K6242Uk1YmY2FFVnegNN5DJmYZPdUvmpvEjMBtqUOawwwPCJg?purpose=inline)

**whisper.cpp / Whisper.NET**

本地 CPU 英文语音识别

首选模型：

`ggml-base.en.bin`

| 模型       | 选择             |
| -------- | -------------- |
| tiny.en  | 性能优先，准确度较低     |
| base.en  | 默认推荐           |
| small.en | 准确度优先，CPU 负担更大 |

建议先用 base.en，实际测试后再决定是否升级 small.en。

模型只在程序启动时加载一次，不得每次识别重新加载。

### **6.2 识别配置**

固定英文：

```
Language = "en";
Translate = false;
NoContext = true;
```

这里的 Translate 必须为 false，因为 Whisper 的 Translate 功能是翻译成英文，而不是翻译成中文。

其他要求：

- CPU 推理。
- 线程数可配置。
- 初始线程数设置为 4。
- 关闭无意义的调试输出。
- 禁止自动切换其他语言。
- 只返回英文识别文本。
- 不允许 Whisper 推理阻塞播放线程。

### **6.3 英文识别过滤**

过滤：

- 空字符串。
- 纯标点符号。
- 明显无意义的单字符结果。
- 重复识别的完全相同短句。

不要过度过滤短句，例如：

- Yes.
- No.
- Go!
- Stop!

这些都是有效英文表达。

## **七、英文翻译为简体中文**

我建议这里不要部署 Hy-MT3。

直接使用 HTTP API 是最简单的方案。

### **7.1 翻译接口**

设计一个独立接口：

```
public interface ITranslator
{
    Task<string> TranslateAsync(
        string englishText,
        CancellationToken cancellationToken);
}
```

实现时采用可配置的 HTTP 翻译服务。

配置项：

```
{
  "Translation": {
    "Endpoint": "",
    "ApiKey": "",
    "Model": "",
    "TimeoutSeconds": 10,
    "TargetLanguage": "简体中文"
  }
}
```

Endpoint、ApiKey、Model 由用户自行填写，不要在程序中写死。

### **7.2 翻译提示词**

固定要求：

```
你是一个实时字幕翻译器。

请将输入的英文翻译为自然、准确的简体中文。

要求：
1. 只输出简体中文译文。
2. 不输出英文原文。
3. 不添加解释、注释和翻译说明。
4. 保留原文中的人名、地名、数字和专有名词。
5. 使用适合视频字幕的简洁表达。
6. 不要擅自补充原文没有的信息。
7. 如果输入不是有效英文语句，返回空字符串。
```

### **7.3 翻译调度**

采用单工作线程，不允许同时发起多个翻译请求。

建议使用：

- 一个正在执行的翻译任务。
- 一个容量为 1 的待翻译槽位。
- 新任务到来时，覆盖尚未开始的旧任务。
- 正在执行的请求不随意中断。
- 切台时取消旧请求。
- HTTP 超时后丢弃本次翻译。

注意：覆盖待翻译任务意味着可能漏掉一句字幕。这是控制延迟的取舍。如果实测翻译速度足够快，可以把容量调整到 2。

## **八、字幕窗口**

单独建立 `SubtitleForm`。

建议功能：

- 置顶显示。
- 黑色半透明背景。
- 白色或浅黄色中文字体。
- 字体大小可调整。
- 支持拖动位置。
- 支持隐藏和显示。
- 支持点击穿透开关。
- 只显示简体中文字幕。
- 不显示英文识别原文。
- 新字幕到达时替换旧字幕。

推荐初始显示参数：

| 项目     | 初始值         |
| ------ | ----------- |
| 字体     | 微软雅黑        |
| 字号     | 24px        |
| 背景     | 黑色，70% 不透明度 |
| 最短显示时间 | 2 秒         |
| 最长显示时间 | 6 秒         |
| 最大行数   | 2 行         |
| 窗口位置   | 播放画面底部      |

字幕显示时长可以根据中文长度适当调整。

UI 更新必须使用 `BeginInvoke` 或等效的 UI 线程调度，禁止后台线程直接修改控件。

## **九、切台、暂停、停止处理**

这是避免旧字幕污染新频道的重要部分。

建立一个全局递增变量：

```
private long _generationId;
```

每次切台、停止播放、重新开始播放时递增。

每个音频块、识别任务、翻译任务都携带当前 `generationId`。

结果返回时：

```
if (task.GenerationId != currentGenerationId)
{
    return;
}
```

处理规则：

| 操作 | 音频    | 识别    | 翻译    | 字幕    |
| -- | ----- | ----- | ----- | ----- |
| 播放 | 正常    | 正常    | 正常    | 显示    |
| 暂停 | 暂停    | 停止接收  | 停止提交  | 保留或清空 |
| 恢复 | 恢复    | 继续    | 继续    | 恢复    |
| 切台 | 清空旧缓冲 | 丢弃旧任务 | 取消旧请求 | 清空    |
| 停止 | 清空    | 停止    | 取消    | 清空    |
| 关闭 | 释放    | 释放    | 释放    | 关闭    |

暂停时不应继续积累识别音频。

切台时不能直接销毁仍被 LibVLC 回调引用的对象，必须先停止旧播放并确保回调不再使用旧缓冲区，再释放资源。

## **十、项目目录结构**

不要拆成太多项目，建议就在现有播放器项目里增加以下目录：

```
IPTV/
│
├── Audio/
│   ├── VlcAudioOutput.cs
│   ├── AudioBuffer.cs
│   ├── AudioResampler.cs
│   └── SpeechChunker.cs
│
├── Speech/
│   ├── WhisperService.cs
│   └── SpeechRecognitionWorker.cs
│
├── Translation/
│   ├── ITranslator.cs
│   ├── HttpTranslator.cs
│   └── TranslationWorker.cs
│
├── Subtitle/
│   ├── SubtitleCoordinator.cs
│   └── SubtitleForm.cs
│
└── Config/
    └── SubtitleOptions.cs
```

各文件职责：

| 文件                         | 职责                     |
| -------------------------- | ---------------------- |
| VlcAudioOutput.cs          | LibVLC 回调和 NAudio 音频输出 |
| AudioBuffer.cs             | 音频数据缓冲                 |
| AudioResampler.cs          | 16kHz 单声道转换            |
| SpeechChunker.cs           | 静音检测和音频切块              |
| WhisperService.cs          | Whisper 模型加载和推理        |
| SpeechRecognitionWorker.cs | 识别后台工作                 |
| ITranslator.cs             | 翻译接口                   |
| HttpTranslator.cs          | HTTP 翻译实现              |
| TranslationWorker.cs       | 翻译任务调度                 |
| SubtitleCoordinator.cs     | 任务串联、GenerationId 管理   |
| SubtitleForm.cs            | 中文字幕窗口                 |
| SubtitleOptions.cs         | 所有配置参数                 |

## **十一、依赖安装**

尽量控制依赖数量。

建议：

1. 继续使用现有 LibVLCSharp 3.x。
2. 使用 NAudio 作为音频输出。
3. 使用 Whisper.NET 及对应的 CPU 运行时，或者直接使用 whisper.cpp 原生 DLL。
4. 使用 .NET 8 自带的 `HttpClient`。
5. 使用 .NET 自带的 JSON 序列化。
6. 不额外引入第三方 VAD 库。

Whisper.NET 和直接 P/Invoke 两种方式只选一种，不要同时使用。

我的倾向是先采用 Whisper.NET，减少自己维护原生接口的工作量。如果它与当前 Windows 部署环境不兼容，再切换到直接 P/Invoke。

模型文件：

```
Models/
└── ggml-base.en.bin
```

模型首次启动时加载，退出时释放。

## **十二、必须实现的异常保护**

以下问题不能导致播放器崩溃：

- 网络断开。
- LibVLC 音频回调异常。
- NAudio 声卡初始化失败。
- 声卡拔出或切换。
- Whisper 模型加载失败。
- Whisper 推理异常。
- 翻译 API 超时。
- 翻译 API 返回错误。
- 翻译接口返回空内容。
- 切台时旧任务尚未结束。
- 播放过程中切换音频格式。

如果翻译服务不可用，播放器继续正常播放，只是不显示新字幕。

如果 Whisper 初始化失败，播放器仍可以正常播放。

如果 NAudio 初始化失败，不能静默地让 LibVLC 音频回调继续吞掉声音，应向用户显示音频输出初始化失败，并恢复原来的 LibVLC 音频输出模式。

## **十三、开发实施顺序**

不要一次性生成全部代码。按下面五个阶段开发，每个阶段必须先通过测试。

1. **阶段一：接管音频输出**
   - 配置 LibVLC 音频回调。
   - 固定输出 FL32、48000Hz、双声道。
   - NAudio WASAPI 正常播放。
   - 验证网络流只连接一次。
   - 测试视频、网络电台、暂停、恢复、停止。

   第一阶段重点：音画同步和播放稳定性
2. **阶段二：音频分流**
   - 将同一份 PCM 数据送入识别缓冲区。
   - 转换为 16kHz 单声道。
   - 每隔一段时间保存 WAV 测试文件。
   - 验证 WAV 能正常听清楚。
   - 确认播放质量没有受到识别分支影响。
3. **阶段三：接入 Whisper**
   - 加载 base.en 模型。
   - 实现静音检测和切块。
   - 识别英文。
   - 控制台输出英文和推理耗时。
   - 测试连续语音和短句。
4. **阶段四：接入翻译**
   - 配置 HTTP 翻译服务。
   - 实现单工作线程和有界待处理槽位。
   - 英文转换成简体中文。
   - 测试网络延迟、超时、失败重试。
5. **阶段五：接入字幕窗口**
   - 创建独立字幕窗口。
   - 接入 GenerationId。
   - 完成切台、停止、关闭处理。
   - 测试连续播放至少 30 分钟。

## **十四、验收标准**

开发完成后，必须逐项测试。

| 测试项目   | 合格标准              |
| ------ | ----------------- |
| 网络连接   | 同一播放任务只打开一次网络流    |
| 声音输出   | 扬声器、耳机均正常         |
| 音质     | 无明显失真、爆音、断续       |
| 视频     | 正常显示              |
| 音画同步   | 长时间播放无持续性漂移       |
| 英文识别   | 能识别正常英语对话         |
| 中文翻译   | 只输出简体中文           |
| 字幕显示   | 不闪烁、不残留旧频道字幕      |
| 切台     | 旧字幕不进入新频道         |
| 暂停     | 不积累待识别音频          |
| API 断网 | 不影响播放             |
| 长时间运行  | 30分钟以上无内存持续增长、无死锁 |

日志建议记录：

```
[Audio] SampleRate=48000 Channels=2
[Audio] CallbackCount=...
[Audio] BufferLevel=...
[Speech] ChunkDuration=...
[Speech] RecognitionTime=...
[Speech] English=...
[Translate] RequestTime=...
[Translate] Chinese=...
[Subtitle] Displayed
[Subtitle] OldGenerationDiscarded
```

## **十五、几个特别重要的技术约束**

这部分请另一个 AI 严格遵守，避免开发过程中走偏。

**1. LibVLC 音频回调的参数处理**

LibVLC 的 `play` 回调中，`count` 表示每个声道的采样数量，不是总 Float 数量。

例如 48000Hz 双声道，回调给出 1200 个采样帧：

- Float 数量：2400。
- PCM 字节数：9600。
- 对应音频时长：25ms。

不能把 `count` 直接当成字节数。官方文档对此有明确说明。

[image](https://www.google.com/s2/favicons?domain=https://docs.videolan.me\&sz=32)

libvlcsharp+1



**2. 音频回调生命周期**

必须正确实现：

- Play
- Pause
- Resume
- Flush
- Drain

特别是 Flush：切台、Seek 等情况下需要清理旧音频缓冲，避免旧音频继续播放。

**3. 音画同步**

LibVLC 回调会提供 PTS（播放时间戳）。NAudio 独立输出音频后，必须考虑 PTS 和 WASAPI 实际播放进度之间的关系。

不能仅凭声音听起来正常就认为音画同步正确。

[image](https://www.google.com/s2/favicons?domain=https://videolan.videolan.me\&sz=32)

videolan.videolan.me+1



**4. 音频格式**

本方案初始统一采用 FL32、48000Hz、双声道，简化 NAudio 播放端的格式管理。

这属于输出格式标准化，不是保证原始编码完全不变。多声道源可能被混合为双声道，44.1kHz 源也可能被重采样。

**5. 播放回调必须轻量**

建议使用 `ArrayPool<float>` 减少频繁内存分配。

不能在回调中执行：

- `Task.Run` 大量创建任务。
- `Dispatcher.Invoke`。
- 文件写入。
- Whisper 推理。
- HTTP 请求。
- 等待锁或等待其他线程。

## **十六、交给开发 AI 的最终指令**

下面这段可以直接放在开发任务书最后：

请严格按照本开发方案实施。

开发时遵守以下原则：

1. 先检查现有项目代码，理解当前 LibVLCSharp 3.x 的初始化、MediaPlayer 生命周期、播放、暂停、停止、切台逻辑。
2. 不要重写现有播放器，不要更换播放引擎。
3. 不要增加第二个 LibVLC 实例，不要重新打开 M3U 网络地址。
4. 不要为了字幕增加 FFmpeg 二次解码。
5. 音频输出由 LibVLC 回调接管，使用 NAudio WASAPI 输出。
6. 播放音频与识别音频必须分流，互不阻塞。
7. 先解决音频播放、缓冲和音画同步，再开发语音识别。
8. Whisper 只加载一次，固定英文识别，使用 base.en CPU 模型。
9. 翻译采用可配置 HTTP API，不部署本地大语言模型。
10. 所有后台任务必须有界，避免内存和延迟无限增长。
11. 切台使用 GenerationId 隔离旧任务。
12. 所有资源必须正确释放，尤其是 LibVLC 回调、NAudio 设备和 Whisper 原生资源。
13. 不允许为了简化代码而忽略异常处理。
14. 不允许用模拟代码、伪代码或未实现的 TODO 冒充完成。
15. 每个阶段都必须提供可编译代码和测试结果。

特别注意：

LibVLC 的音频回调会完全替代默认音频输出。NAudio 必须真正承担播放工作。必须正确处理 PCM 数据长度、声道数、PTS、Flush、Pause 和 Drain。

请先实施阶段一，只修改必要文件。阶段一通过实际测试后，再继续阶段二。不要一次生成所有模块，也不要擅自改变本方案的技术选型。

最终交付：

- 完整可编译的 .NET 8 源代码。
- 所有新增 NuGet 依赖及版本。
- Whisper 模型及原生运行时部署说明。
- 配置文件示例。
- 编译和运行说明。
- 各阶段测试结果及已知问题。

## **十七、官方技术参考**

开发 AI 应当优先参考这些资料，而不是凭印象编写回调：

- [LibVLCSharp MediaPlayer API](https://docs.videolan.me/libvlcsharp/api/LibVLCSharp.Shared.MediaPlayer.html?utm_source=chatgpt.com)：`SetAudioCallbacks`、`SetAudioFormat`。
- [LibVLC 3.0 Audio Callback API](https://videolan.videolan.me/vlc-3.0/group__libvlc__media__player.html?utm_source=chatgpt.com)：回调参数、PTS、音频缓冲机制。
- [whisper.cpp Stream 示例](https://github.com/ggml-org/whisper.cpp/blob/master/examples/stream/stream.cpp?utm_source=chatgpt.com)：英文模型、线程参数和音频输入方式。

**我的最后一个建议：先不要让 AI 写 Whisper 和翻译部分。第一阶段只验证 LibVLC → NAudio → 扬声器这一条链路。**

因为这一步涉及播放器音频时钟接管，是整个项目最容易出问题的地方。只要音频接管、播放稳定和音画同步通过，后面的英文识别、中文翻译和字幕窗口就相对独立了。