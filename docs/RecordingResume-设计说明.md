# 录像断点续录 — 详细设计（待评审）

| 项 | 值 |
|---|---|
| 版本 | **v0.3**（根据第二轮评审的 4 项设计漏洞 + 2 处细节修订；Q8/Q9 已确认） |
| 日期 | 2026-12-06 |
| 状态 | **待评审**（文末 9 个问题中，Q8/Q9 已由评审确认，其余 7 项待拍板） |
| 适用范围 | `IptvDesktop` 后台 TS 录制链路（不含托盘常驻） |
| 前置基线 | `34c0c68`（当前 HEAD；**本设计文档尚未提交，实施前请以 `git rev-parse --short HEAD` 实际值刷新本行**） |

## 修订对照

### v0.2 → v0.3（第二轮评审）

| # | 评审问题 | 本版处理 | 落点 |
|---|---|---|---|
| 1 | `Scan()` 清了 `postAction`，弹窗拿不到原动作、勾选也无东西可保留 | `Scan()` **只改状态、不清动作**；账本增只读来源字段 `originalPostAction` 供弹窗展示；清零动作挪到用户决策分支，以 `preservePostAction` 显式参数控制 | §5.1、§5.3.4、§6 |
| 2 | 【保存片段】/【续录】跳过崩溃段的 188 对齐截断、trim、PTS 探测 | 新增统一前置步骤 `SealRecoveredSegment(lastSeg)`：**物理截断到 188 整数倍 → 逐段 trim → PTS 探测 → SRT flush → 账本更新**；两个恢复分支执行前强制调用；§5.3.3 单段分支明确前置条件 | §5.3.3、§5.3.4、§5.5 |
| 3 | PTS 33-bit 回绕与离群跳变会把字幕时间轴炸成负数 | `TsPtsProbe` 增加 wrap-around 处理（`+ 1L << 33`）、墙钟合理性校验、超界回退 + Warn 日志 | §5.5 |
| 4 | 多段 FFmpeg concat 无视用户 `_convertToMp4`，单段 .ts / 多段 .mp4 行为不一致 | concat 输出格式跟随用户设置：开启 → `.mp4`；未开启 → `-f mpegts <final.ts>`，同样重整流但不换容器 | §5.3.3、§5.5 |
| 5 | `Directory.EnumerateFiles(root, ".iptv-session-*/state.json")` 在 .NET 不支持父目录通配符 | 伪代码改为先 `EnumerateDirectories(root, ".iptv-session-*", TopDirectoryOnly)` 再拼 `state.json` | §5.3.4 |
| 6 | 基线哈希需按最终提交刷新 | 表头改为动态取值说明，并标注本文件尚未提交 | 表头 |

### v0.1 → v0.2（第一轮评审，保留供追溯）

| # | 问题 | 处理 |
|---|---|---|
| 1 | 双开误杀活跃录制 | `session.lock`（`FileShare.None`）持有 + `Scan()` 试开跳过 |
| 2 | 全局 SRT 重写丢前段字幕、墙钟漂移 | 每段独立 `seg-NNN.srt` + `Playing` 即时写 `playingOffsetMs` + PTS 基准优先、墙钟回退 |
| 3a | 接缝纯音频残留 | 每段封段时单独 trim |
| 3b | 硬拼 DTS/CC 断裂 | FFmpeg concat 优先、失败回退字节拼接；R2 真机验证提前到 P2 |
| 4 | 改源后无法续录 | 账本持久化完整 `channel` 快照，不反查片源目录 |
| 5 | 隔夜 `postAction` 误关机 | 决策分支清除 + 显式勾选；「保存片段/丢弃」永不执行 |
| 6 | 断流未定义、落盘覆盖 | §2.2 明确断流直接结单（Q8 已确认）；落盘前二次 `File.Exists` 检查 |

---

## 1. 背景与动机

当前录制链路把直播流**直接**写进最终 `.ts` 文件（`RecordingService.cs:116`）：

```
:sout=#standard{access=file,mux=ts,dst='<最终路径>.ts'}
```

一旦进程崩溃、断电、系统休眠或磁盘写满，会留下一个尾部可能不完整、且没有状态记录的 `.ts` 文件。现有代码对此的处理是：

- `RecordingService.cs:81-84`：下次录制若同名文件已存在，自动加 `_2`、`_3` 后缀新建文件，**从不续写**；
- `RecordingService.cs:25`：`_subtitles` 全在内存，崩溃后外挂 SRT 一并丢失；
- `RecordingService.cs:215-220,222-239`：片头对齐和 SRT 写入都只在正常 `Stop()` 时执行，异常退出路径完全绕过。

结果：录一场 2 小时节目，在第 1 小时 50 分崩溃，用户只能得到两个孤立文件（其中前一个可能无法播放），且没有字幕。

**目标**：让中断的录制会话可恢复，用户显式选择「续录 / 保存已录片段 / 丢弃」；续录完成后产出一个**单一、可播放、带完整外挂字幕**的 `.ts`（或 `.mp4`）。

---

## 2. 目标 / 非目标

### 2.1 目标

1. 正常录制的行为、文件命名和外观**零变化**（单段录制退化为会话内 trim + `File.Move`）。
2. 崩溃/断电后重启，能自动发现上次未完成的会话并提示用户；**不误判其它进程正在进行的录制**。
3. 续录产出单一文件，不产生 `_2`、`_3` 碎片；容器格式与用户设置一致（`.ts` 或 `.mp4`）。
4. 字幕跨段连续，时间轴按真实视频 PTS/PCR 衔接，且崩溃不会丢失已录段的字幕。
5. 核心算法可脱离 VLC、网络和真实文件系统做单元测试。
6. 不引入新的 NuGet 依赖；FFmpeg 为可选增强，不是硬依赖。

### 2.2 非目标（含评审确认的行为边界）

- 不做「自动无提示续录」——必须用户确认。
- 不做跨频道续录（换频道只能"保存片段"或"丢弃"）。
- 不修复旧版本已遗留的孤立 `.ts` 文件（本设计只处理新会话目录）。
- **网络断流（`:http-reconnect` 重连失败、`OnRecorderError` / `OnRecorderEndReached`）沿用现有行为：直接 `Stop()` 结单并通知用户"录像因流中断已保存"，不进入分段恢复。** 分段恢复只用于"进程级中断"（崩溃/断电/强杀）。Q8 已确认此边界；后续若要支持"断流自动开 seg-N+1"，在本会话骨架上扩展即可。
- 不改变定时录制的时间重叠校验逻辑（已由 `ScheduledRecordStore.cs:54-86` 实现）。
- 不强制要求 FFmpeg；仅在用户已配置且可用时走 concat 增强路径。
- 不做托盘常驻（独立需求）。

---

## 3. 现状代码证据

| 位置 | 现状 | 本设计的改动 |
|---|---|---|
| `Program.cs:40` | 仅 `Application.Run(new MainForm())`，**无单实例 Mutex** | 不引入全局 Mutex（会改变用户双开习惯）；改用会话级 `session.lock` 做录制独占 |
| `RecordingService.cs:68-85` | `BuildOutputFilePath` 同名加 `_2` | 保留该函数；改为在会话完结时才调用，且落盘前二次防冲突 |
| `RecordingService.cs:116` | VLC `access=file` 直写最终路径 | 改为直写会话目录下的 `seg-NNN.ts` |
| `RecordingService.cs:146-168` | `AppendSubtitle` 只入内存 `List`，4 秒固定时长 | 改为按段写 `seg-NNN.srt`，段内时间即时减去 `playingOffsetMs` |
| `RecordingService.cs:189,225-236` | 时长用墙钟 `_clock.Elapsed`；仅字幕做 `shift` 平移；`:http-reconnect` 空等期间墙钟照走 | 账本每段单独记 `playingOffsetMs`；字幕偏移基准优先用 TS 的 PCR/PTS 首尾差（含回绕处理），墙钟仅回退 |
| `RecordingService.cs:172-258` | `Stop()` 内 trim + 写 SRT + 计算字节数 | 改为"封段（含逐段 trim）→ 合并 → 合并 SRT → 清理会话" |
| `RecordingService.cs:381-462` | `TrimLeadingAudioOnlyPrefix` 按 188 字节包扫描前 16MB | 逻辑不动，但改为**每段封段时各调用一次**（临时文件落在会话目录内） |
| `RecordingService.cs:595-648` | `TryRemuxToMp4` 为 `-y -i joined.ts -c copy` | 多段时新增 FFmpeg concat 路径；输出容器跟随 `_convertToMp4` |
| `RecordingController.cs:64-79` | `SetConvertToMp4` 控制 `_convertToMp4` | 作为 concat 输出格式的唯一依据 |
| `RecordingController.cs:133-164` | `StartCore` 检查 500MB 可用空间 | 续录时改为检查 `已录字节数 + 500MB` |
| `RecordingController.cs:248-270,272-308` | `OnRecordingEnded` → FFmpeg 转 MP4 → 通知 | 单段路径不动；多段路径接入 concat 结果后走同一通知链路 |
| `RecordingController.cs:331-360` | `RefreshUi` 定时停录后 `Stop()` | **不动** |
| `ScheduledRecordTask.cs:11-24` | 定时任务含 `Channel/StartAtLocal/DurationMinutes/PostAction` | 账本持久化任务快照 + `originalPostAction` 只读来源；**恢复时按用户决策清除** |
| `ScheduledRecordStore.cs:99-116` | `PopNextDue` 出队后写回失败仅告警 | 不变；`postAction` 改由账本承载 |
| `CacheStore.cs:21-47` | 缓存目录启动解析一次，降级到 `%TEMP%` 不回迁 | 账本**不放缓存目录**，放录像目录，避免该问题 |

**关键技术判断**：不使用 VLC 的 `sout-file-append`。理由：
1. `access=file` 默认是 `wb`（截断）模式，`append` 选项行为随 VLC 版本变化，属于不可控依赖；
2. 即使 append 成功，崩溃时文件尾部仍可能是不完整的 188 字节包，恢复时一样要截断；
3. 分段方案让每段独立、可校验、可跳坏段，且核心逻辑可单测。

---

## 4. 总体设计

```
正常录制：
  Start() → 建会话目录 + 持有 session.lock(FileShare.None)
          → seg-001.ts ← VLC sout
          │ 每 5s 原子写 state.json（当前段字节数、playingOffsetMs、累计时长）
          │ Playing 事件即时记录 playingOffsetMs（不等心跳）
          │ AppendSubtitle → 写 seg-001.srt（段内相对时间）
  Stop()  → 关 player → 等句柄释放 → 封段
          → 该段单独 TrimLeadingAudioOnlyPrefix（临时文件在会话目录内）
          → status=finalizing
          → 合并（容器跟随 _convertToMp4）：
              1 段      → File.Move 到 finalPath（.ts）
              多段+FFmpeg → ffmpeg concat：开启 MP4 → .mp4；未开启 → -f mpegts .ts
              多段无FFmpeg → 按序字节拼接为 .ts（告警 R2）
          → 合并各段 .srt（偏移取 PCR/PTS 首尾差，含回绕处理）→ 最终 .srt
          → 二次检查 finalPath 冲突 → 释放 session.lock → 删会话目录
          → RecordingEnded → 既有通知链路

崩溃恢复：
  启动扫描录像目录下的 .iptv-session-*/state.json（先枚举目录再拼文件）
    └ 先尝试以 FileShare.None 打开 session.lock
         ├ 打开失败（IOException）→ 有进程持有锁 = 活跃录制，跳过（不提示、不改状态）
         └ 打开成功 → 立即释放，判定为可恢复会话：
              ├ status=recording   → 改判 interrupted（【不改 postAction】）
              ├ status=finalizing  → 标记"合并未完成"
              └ status=interrupted / 损坏 → 直接加入待提示列表
    ── 不在这里清 postAction；弹窗从 originalPostAction 读原文案 ──

  用户决策（此刻才决定 postAction 去留）：
    ├ 续录 + 勾选   → SealRecoveredSegment(末段) → StartResume(preservePostAction: true)
    ├ 续录 + 未勾选 → SealRecoveredSegment(末段) → StartResume(preservePostAction: false)
    ├ 保存片段     → SealRecoveredSegment(末段) → 合并 → 清 postAction（永不执行）
    └ 丢弃         → 删会话目录 → 清 postAction（永不执行）
```

### 4.1 目录布局

```
D:\Recordings\
├── BBC_World_20261206-120000.ts          ← 仅在完结后出现（用户看到的文件）
├── BBC_World_20261206-120000.srt         ← 外挂字幕（由各段 SRT 合并而来）
└── .iptv-session-{guid}\                  ← 隐藏目录（录制中/中断后存在）
    ├── state.json                        ← 原子写的会话账本
    ├── session.lock                      ← 独占锁文件（录制期间 FileShare.None 持有）
    ├── seg-001.ts
    ├── seg-001.srt                       ← 段内相对时间，崩溃不丢
    ├── seg-002.ts                        ← 续录产生
    ├── seg-002.srt
    └── list.txt                          ← FFmpeg concat 清单（多段时临时生成）
```

会话目录以 `.iptv-session-` 开头，Windows 资源管理器默认不显示；完结后整目录删除。`session.lock` 内容为空，只用于 `FileShare.None` 的独占语义；进程崩溃时 OS 自动释放句柄，锁文件保留但可重新打开。

**双开安全性**：窗口 A 正在录制并持有锁；窗口 B 启动扫描时 `File.Open(session.lock, FileShare.None)` 抛 `IOException` → 跳过该会话，不会误判为崩溃，也不会抢着保存/丢弃。

---

## 5. 详细设计

### 5.1 账本 `state.json`

```json
{
  "schemaVersion": 2,
  "sessionId": "0f3a...",
  "channel": {
    "Id": "cn.bbc.world",
    "Name": "BBC World",
    "Url": "http://...",
    "Headers": { "User-Agent": "...", "Referer": "..." }
  },
  "channelKey": "sha256(url + sorted(headers))",
  "startedAtLocal": "2026-12-06T12:00:00+08:00",
  "finalPath": "D:\\Recordings\\BBC_World_20261206-120000.ts",
  "status": "recording",
  "segments": [
    {
      "file": "seg-001.ts",
      "srt": "seg-001.srt",
      "bytes": 12345678,
      "playingOffsetMs": 15000,
      "wallDurationMs": 6600000,
      "videoDurationMs": 6585000,
      "ptsStart": 123456789000,
      "ptsEnd": 130041789000,
      "ptsSource": "TS"
    }
  ],
  "scheduledTaskId": null,
  "postAction": "None",
  "originalPostAction": "ShutdownPc",
  "updatedAtLocal": "2026-12-06T13:50:00+08:00"
}
```

字段说明：

| 字段 | 用途 | 缺失/异常时 |
|---|---|---|
| `schemaVersion` | v0.1 为 1，本版为 2（结构变化） | ≠2 时拒绝自动续录，仅允许"保存片段"；v1 账本走只读兼容解析 |
| `channel` | **完整频道快照**（Id/Name/Url/Headers 明文），续录直接复用，不反查片源目录 | 缺 `Url` → 禁用"续录"；Headers 缺则按无自定义头处理 |
| `channelKey` | 校验续录频道一致，防止 BBC 断线后续到 CNN | 不匹配 → 禁用"续录"按钮 |
| `finalPath` | 完结时的目标文件路径；会话创建时由 `BuildOutputFilePath` 确定 | 落盘前二次检查冲突，冲突则重新生成并写回账本（§5.3.3） |
| `status` | 状态机，见 §5.2 | 未知值 → 按 `interrupted` 处理 |
| `segments[].bytes` | 已确认写入的字节数；合并和截断依据 | 以磁盘实际长度重算并告警 |
| `segments[].srt` | 该段独立字幕文件名 | 缺失 → 该段无字幕，其余段照常合并 |
| `segments[].playingOffsetMs` | VLC `Playing` 事件触发时的墙钟偏移；**即时写入，不等心跳** | 缺失 → 取 0 并告警 |
| `segments[].wallDurationMs` | 墙钟时长（含建连/重连空等），仅回退用 | 从 `RecordingResult.Duration` 补齐 |
| `segments[].videoDurationMs` | PTS 差值或回退值算出的真实视频时长 | 见 §5.5 PTS 算法 |
| `segments[].ptsStart/ptsEnd` | 该段 TS 的首/末 PTS（90kHz，33-bit） | 缺失 → 回退墙钟 |
| `segments[].ptsSource` | `"TS"` 表示 PTS 有效；`"Fallback"` 表示用了墙钟回退 | 缺省按 `"Fallback"` 处理并告警 |
| `postAction` | **可执行动作**；仅"续录 + 用户显式勾选"时保持非 None，其余决策分支一律清零 | 空则跳过 |
| `originalPostAction` | **只读来源字段**；保存定时任务的原始意图，仅供恢复弹窗展示文案，永不执行 | 空则不显示勾选框 |

**关于 `postAction` 的时序（第二轮评审第 1 条）**：
- `Scan()` 阶段**只**把 `recording` 改判为 `interrupted`，**绝不修改** `postAction` 或 `originalPostAction`；
- 弹窗文案从 `originalPostAction` 读取，因此隔夜任务仍能显示"关闭电脑/关闭软件"；
- 清零发生在用户决策那一刻：选【保存片段】【丢弃】或未勾选的【续录】时，`StartResume(preservePostAction: false)` 或等价分支显式写 `postAction = None`；
- 用户点"本次不再提示"只影响当前会话提示，不清除任何字段。

写入策略：**原子写**（GUID 临时名 → `File.Move(tmp, state.json, overwrite:true)`），与 `CacheStore.TryWriteJson` 同构。时机：

1. 会话创建（status=recording，segments 为空）；
2. VLC `Playing` 事件触发时**立即**写 `playingOffsetMs`（不等 5 秒心跳）；
3. 每 5 秒心跳（更新当前段字节数、墙钟时长、`updatedAtLocal`）；
4. 段结束 / 状态迁移 / 用户决策时（同步写）。

原子写保证：最坏丢失最近 5 秒的**统计值**，不会损坏账本，也不会丢失视频数据。

### 5.2 状态机

```
                 Start() + 持有 session.lock
                    │
                    ▼
              ┌───────────┐
              │ recording │◄──────────────┐
              └─────┬─────┘               │ 续录：SealRecoveredSegment → 新建 seg-N+1 + 重新持锁
                    │                     │
       正常 Stop    │  进程崩溃/断电      │
       定时到点/    │  （锁随进程释放）   │
       磁盘满       │                     │
   网络断流→直接结单│                     │
   （§2.2，不进恢复）                     │
                    ▼                     ▼
              ┌───────────┐         ┌─────────────┐
              │finalizing │         │ interrupted │
              └─────┬─────┘         └──────┬──────┘
                    │                      │
          合并成功  │  合并失败            │ 用户决策（此处才处理 postAction）
                    ▼                      ▼
              ┌───────────┐      ┌────────┼─────────┐
              │ completed │      │ 续录   │保存片段 │丢弃
              └───────────┘      └────────┴─────────┘
                                       │     │
                    SealRecoveredSegment 前置（所有恢复分支）
                                       │     │
                                       │     └──► finalizing ──► completed（清 postAction，不执行）
                                       └──► recording
                                            （仅显式勾选时保留 postAction）

  completed / discarded：释放锁 → 会话目录删除，账本不再存在。
```

- `finalizing` 状态下若进程崩溃 → 启动时检测到"合并未完成"，提供「重试合并」和「删除会话」。
- 状态迁移的每次写入都同步落盘，不依赖异步心跳。
- **扫描时若 `session.lock` 已被占用，整个会话跳过，不改变任何状态**（双开安全）。
- **`Scan()` 不修改 `postAction`**（第二轮评审第 1 条）。

### 5.3 核心流程

#### 5.3.1 开始录制（`RecordingService.Start` 改造）

1. 若已有会话在跑，先 `Stop()`（沿用 `:93-94` 行为）。
2. 计算 `finalPath = BuildOutputFilePath(dir, channel.Name, DateTime.Now)`——**一次确定，冻结在账本里**（落盘前仍做二次冲突检查）。
3. 创建 `.iptv-session-{guid}/`，写入初始 `state.json`（schemaVersion=2，含完整 `channel` 快照）。
4. **创建并持有 `session.lock`**：`new FileStream(lockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None)`，句柄存入字段，生命周期与会话一致；`Stop()`/丢弃/完结时释放。若创建时抛 `IOException`（锁被占用）→ 拒绝启动并提示"另一个播放器实例正在录制同一目录"。
5. 创建 `seg-001.ts` 和 `seg-001.srt`，`:sout` 的 `dst` 指向前者（其余 media option 完全沿用 `:103-117`）。
6. `_clock.Restart()`，`_isRecording = true`。
7. VLC `Playing` 事件触发时，**立即**把 `_clock.Elapsed` 写入 `segments[^1].playingOffsetMs`（覆盖内存并同步账本）。

**续录入口** `StartResume(sessionId, channel, preservePostAction, ...)`：
- 校验 `channelKey` 匹配、`schemaVersion==2`、锁可获取；
- 直接用账本里的 `channel` 快照启动（**不反查当前片源目录**）；
- 恢复 `segments` 列表与字幕偏移基准；
- `preservePostAction == false` 时同步把 `postAction` 清为 `None`；
- 新建 `seg-{N+1}.ts` / `seg-{N+1}.srt` 并启动。

#### 5.3.2 字幕按段独立写（`AppendSubtitle` 改造）

**设计原则：新进程永远不重写历史段的 SRT。**

现有 `:146-168` 的锁内去重逻辑保留（同上一条去重、修正上一条 End、4 秒固定时长），但写入目标改为**当前段的 `seg-NNN.srt`**：

```
段内相对时间 = _clock.Elapsed - playingOffsetMs   // playingOffsetMs 已在 Playing 事件即时确定
实际写入 SRT 的时间 = 段内相对时间（不做跨段偏移）
```

- 每段一个独立 SRT 文件，用 `FileMode.Append` 追加，3 秒或 20 条节流落盘；
- 该段封段时 flush 一次，之后**只读不写**；
- 续录的新进程只写自己的 `seg-N+1.srt`，不会触碰 `seg-001.srt` → 崩溃不丢前段字幕；
- 最终 SRT 由 §5.3.3 的合并步骤按段拼接生成，段 N 的时间加上前面各段的**真实视频时长**累计偏移；
- 现有 `RecordingService.cs:225-236` 的 `shift` 平移逻辑被本设计吸收（`playingOffsetMs` 在段内即时减去），不再在 `Stop()` 时集中处理。

#### 5.3.3 正常停止（`RecordingService.Stop` 改造）

保持 `RecordingResult` 类型和 `RecordingEnded` 事件签名不变（`RecordingService.cs:8-15,54`），内部改为：

1. 解绑事件、停 `MediaPlayer`、按 §5.5 探测句柄释放（**不固定 sleep**）；
2. **封段**：当前段实际字节数、`playingOffsetMs`、`wallDurationMs` 写入账本；flush `seg-NNN.srt`；
3. **该段单独 trim**：在会话目录内调用 `TrimLeadingAudioOnlyPrefix(seg-NNN.ts)`，临时文件留在会话目录；同步刷新账本 `bytes`；
4. 解析该段 TS 的首/末 PTS（或 PCR）→ 写入 `ptsStart/ptsEnd/videoDurationMs/ptsSource`；按 §5.5 处理回绕与离群值；
5. 状态 → `finalizing`（同步写账本）；
6. **合并（三种路径，容器跟随 `RecordingController._convertToMp4`）**：
   - **1 段**：前置条件是该段已完成第 2–4 步（正常停止由本流程完成；恢复分支由 `SealRecoveredSegment` 完成）；`File.Move(seg-001.ts, finalPath)`，无字节拼接；
   - **多段 + FFmpeg 可用**：生成 `list.txt`（`file 'seg-NNN.ts'` …），调用 concat：
     - `_convertToMp4 == true`：`ffmpeg -f concat -safe 0 -i list.txt -c copy -movflags +faststart <final.mp4>`
     - `_convertToMp4 == false`：`ffmpeg -f concat -safe 0 -i list.txt -c copy -f mpegts <final.ts>`
     - 两条路径都用 concat 分离器重整流但不重编码；失败则回退到字节拼接并告警；
   - **多段 + 无 FFmpeg**：按文件名序号流式 `CopyTo` 到 `finalPath + ".merging.tmp"`，每段写入前**物理截断**到 188 整数倍（尾部不足 188 字节丢弃并告警）；然后 `File.Move(tmp, finalPath, overwrite:false)`；
7. **落盘防冲突**：在执行第 6 步的 `File.Move` 前再次 `File.Exists(finalPath)`；若已被占用 → 重新调用 `BuildOutputFilePath` 生成新路径，写回账本 `finalPath`，并用新路径继续；同名 `.srt` 同样检查；
8. **合并 SRT**：按段顺序读取各 `seg-NNN.srt`，段 N 的每条时间 += 前 N-1 段的 `videoDurationMs` 之和（回退值见 §5.5）；写出最终 `finalPath` 同名的 `.srt`；
9. **清理**：释放 `session.lock`，删除会话目录；
10. 组装并返回 `RecordingResult`（`Duration` 为各段 `videoDurationMs` 之和，`FileBytes` 为最终文件实际长度，`StoppedByError` 沿用现有语义）。

`RecordingController` 的通知链路不变；多段 concat 输出 `.mp4` 时，`FinalizeAndNotify`（`:272-308`）会因文件已是 `.mp4` 而跳过重复 remux。

#### 5.3.4 启动恢复（`RecordingSessionRecovery.Scan`）

在 `MainForm` 启动流程中（主题与缓存初始化之后、首次引导之前）调用：

```
foreach (var sessionDir in Directory.EnumerateDirectories(
            recordingsRoot, ".iptv-session-*", SearchOption.TopDirectoryOnly))
{
    var stateFile = Path.Combine(sessionDir, "state.json");
    if (!File.Exists(stateFile)) continue;
    // 解析失败 → 记为"损坏会话"

    var lockPath = Path.Combine(sessionDir, "session.lock");
    try {
        using var probe = File.Open(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    } catch (IOException) {
        continue;   // 活跃会话，跳过；不提示、不改状态
    }

    // 确认是崩溃会话：
    // status == recording   → 改判 interrupted（【仅改状态，不动 postAction / originalPostAction】）
    // status == finalizing  → 标记"合并未完成"
    // status == interrupted / 损坏 → 直接加入待提示列表
}
```

> 注意：不要在父目录用 `Directory.EnumerateFiles(root, ".iptv-session-*/state.json")`——.NET 不支持父路径的通配符；先枚举目录再拼文件名。

提示 UI（模态，因为是重要决策）：

> 检测到上次录制未完成：BBC World，已录 1 小时 50 分。
> ☐ 续录完成后仍执行原定时动作「关闭电脑」（仅当 `originalPostAction != None` 时显示）

**用户决策分支（postAction 的唯一处理点）**：

- **续录**：
  1. 先调用 `SealRecoveredSegment(lastSeg)`（见下）封死崩溃段；
  2. `StartResume(sessionId, preservePostAction: 复选框.Checked, ...)`：
     - 勾选 → 保留 `postAction`（来自原值），完结后由既有 `ScheduledCompletionCallback` 逻辑执行；
     - 未勾选 → `StartResume` 内写 `postAction = None`；
  3. 频道直接用账本 `channel` 快照，不反查片源目录；
- **保存已录片段**：
  1. 先调用 `SealRecoveredSegment(lastSeg)`；
  2. 走 §5.3.3 的 6–10 步（**因为已 seal，单段分支的 2–4 步前置条件满足**）；
  3. 写 `postAction = None`，**永不执行**原定时动作；
- **丢弃**：删除会话目录，写 `postAction = None`，记一条 Info 日志，**永不执行**原定时动作；
- 用户点"本次不再提示"只影响当前提示，不修改账本任何字段。

**`SealRecoveredSegment(lastSeg)`（新增统一前置步骤，第二轮评审第 2 条）**：

```
输入：会话目录 + 账本中最后一段
1. 物理对齐截断：
     valid = TruncateToPacketBoundary(min(File.Length, ledgerBytes))
     if (valid < File.Length) → 用 FileStream.SetLength(valid) 真正截断并告警
     // 必须是物理截断：字节拼接分支和 FFmpeg concat 分支都要读到干净的段
2. TrimLeadingAudioOnlyPrefix(seg-NNN.ts) → 临时文件留在会话目录
3. TsPtsProbe.ReadRange(seg-NNN.ts) → 写 ptsStart/ptsEnd/videoDurationMs/ptsSource
4. flush / 检查 seg-NNN.srt（缺失则该段无字幕，其余段照常）
5. 刷新账本 bytes、wallDurationMs、updatedAtLocal（原子写）
6. 之后才允许进入「续录」或「保存片段」的合并流程
```

正常停止路径的 2–4 步与 `SealRecoveredSegment` 共用同一组底层方法，避免两套逻辑漂移。

若同时发现多个待恢复会话，逐个提示（常态为 1 个）。

### 5.4 新增 / 修改的类

| 类 | 文件 | 职责 |
|---|---|---|
| `RecordingSessionState` | `Models/RecordingSessionState.cs`（新增） | 账本 DTO + `SegmentInfo` + 完整 `Channel` 快照 + `postAction`/`originalPostAction` 双字段 |
| `RecordingSessionStore` | `Services/RecordingSessionStore.cs`（新增） | 会话目录创建、原子读写账本、状态迁移、**`session.lock` 持有与试开**；可注入假文件系统做单测 |
| `TsSegmentMerger` | `Services/TsSegmentMerger.cs`（新增） | 纯函数：188 包边界截断（含**物理截断**）、顺序合并、逐段 trim 调用 |
| `TsPtsProbe` | `Services/TsPtsProbe.cs`（新增） | 纯函数：解析首/末 PTS（或 PCR），**含 33-bit 回绕与离群值回退** |
| `SegmentSrtCombiner` | `Services/SegmentSrtCombiner.cs`（新增） | 纯函数：按段 SRT + 各段视频时长合并为最终 SRT |
| `FfmpegConcatRemuxer` | `Services/FfmpegConcatRemuxer.cs`（新增） | 生成 concat 清单并按 `_convertToMp4` 输出 `.mp4` 或 `-f mpegts .ts`；失败回退 |
| `RecordingSessionRecovery` | `Services/RecordingSessionRecovery.cs`（新增） | 启动扫描（含锁检测）、恢复决策数据、`SealRecoveredSegment` 调度 |
| `RecordingService` | 修改 | `Start` 改分段+持锁；新增 `StartResume(preservePostAction)`；`Stop` 改逐段 trim/合并；`AppendSubtitle` 改按段写 SRT |
| `RecordingController` | 修改 | 暴露恢复入口与 `_convertToMp4` 给 concat 路径；磁盘检查考虑已录大小 |
| `MainForm` | 修改 | 启动时调用恢复扫描并弹提示（含 postAction 复选框） |
| `RecordingResult` | 不变 | 签名保持不变，避免影响通知链路 |

依赖注入建议：`RecordingSessionStore` 构造函数接受一个轻量 `IFileSystem` 抽象（仅 `File.Exists/ReadAllText/WriteAllText/Move/Copy/Open`、`Directory.Create/Delete/EnumerateDirectories`、`FileStream` 打开），测试用内存实现。**不引入第三方库**。

### 5.5 关键算法

#### 会话锁

```
持有：new FileStream(lockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None)
      句柄存 _sessionLock 字段，与会话同生命周期；Dispose/Stop 释放
试开：try { using var probe = File.Open(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
      catch (IOException) { /* 活跃会话，跳过 */ }
说明：进程崩溃时 OS 自动释放句柄，锁文件仍在但可打开 → 被判为可恢复会话
```

#### TS 包边界截断（含物理截断）

```
TruncateToPacketBoundary(long length) → long：
    return length - (length % 188)

非破坏式（字节拼接读取时）：只读取前 validLength 字节
破坏式（SealRecoveredSegment 时）：FileStream.SetLength(validLength) 真正截断
    —— 必须做，否则 FFmpeg concat 分支也会读到尾部碎包
```

#### 逐段 trim

```
封段时：TrimLeadingAudioOnlyPrefix(seg-NNN.ts)
  - 现有 :381-462 逻辑原样复用（它本来就在 .ts 同目录写 .trim.tmp）
  - 输入已在会话目录 → .trim.tmp 也落在会话目录，不会在最终目录闪现
  - 每段都做 → 接缝处不再残留纯音频包
  - 单段路径同样先 trim 再 File.Move
```

#### PTS 探测、33-bit 回绕与离群值回退（第二轮评审第 3 条）

```
TsPtsProbe.ReadRange(segmentPath):
  - 从 PAT/PMT 找 PCR PID 与视频 PID
  - 扫描该段前 N 包取首个 PTS、末 N 包取末个 PTS（90kHz，33-bit）
  - 返回 (ptsStart, ptsEnd) 或 null（无 PCR/PTS 的纯数据段）

计算 videoDurationMs：
  long wallMs = wallDurationMs - playingOffsetMs;      // 墙钟参考，可能含空等但为正
  if (ptsStart == null || ptsEnd == null) → 回退 wallMs，ptsSource = "Fallback"

  long raw = ptsEnd.Value - ptsStart.Value;
  if (raw < 0) raw += (1L << 33);                       // 33-bit 回绕（2^33 ≈ 26.5h @90kHz）

  double ptsMs = raw / 90.0;
  if (raw <= 0 || ptsMs <= 0 || ptsMs < wallMs * 0.5 || ptsMs > wallMs * 1.5)
  {
      AppLog.Warn($"[Record] 段 PTS 差值异常（raw={raw}, ptsMs={ptsMs:F0}, 墙钟={wallMs}ms），回退墙钟");
      videoDurationMs = Math.Max(0, wallMs);
      ptsSource = "Fallback";
  }
  else
  {
      videoDurationMs = (long)ptsMs;
      ptsSource = "TS";
  }
```

- 50% 容差区间用于拦截"上游切广告/切源导致 PTS 跳几小时"的离群值；阈值可在实现时评审微调。
- 回退时写 Warn 日志，`ptsSource = "Fallback"` 让后续合并 SRT 时也能识别。
- **为什么要回退**：若直接把负 PTS 差值或异常大值写进账本，段 N 的字幕偏移会把整条时间轴炸成负数或跳到几小时后。

#### 合并策略与容器跟随（第二轮评审第 4 条）

```
if segments.Count == 1:
    File.Move(seg-001.ts, finalPath)        // 已 seal（对齐 + trim + PTS），无拼接

else if FfmpegConcatRemuxer.IsAvailable:
    list.txt = 每行 "file 'seg-NNN.ts'"
    if (_convertToMp4):
        ffmpeg -f concat -safe 0 -i list.txt -c copy -movflags +faststart <final.mp4>
    else:
        ffmpeg -f concat -safe 0 -i list.txt -c copy -f mpegts <final.ts>
    // concat 分离器让 FFmpeg 自行处理各段 PTS 基准与 CC 断裂，不重编码
    // 成功 → 直接产出用户期望的容器；失败 → 告警并回退字节拼接

else:
    foreach segment in segments.OrderBy(s => s.FileName):
        if (!File.Exists) → 抛 SegmentMissingException
        valid = TruncateToPacketBoundary(...)   // 段已由 SealRecoveredSegment 物理截断
        CopyExactly(input, output, valid)       // 逐包校验 0x47，异常包计数告警
    → 产出 .ts；R2 真机验证必须在 P2 完成
```

注意：concat demuxer 要求各段编码参数一致；实现时对 FFmpeg 输出做退出码与时长双重校验（`ffprobe` 可选），失败必须回退，不能 silently 接受坏文件。

#### VLC 句柄释放等待（替代固定 sleep）

```
for i in 1..20:
    try { 用 FileShare.None 独占打开当前段文件 1ms；成功 → break }
    catch (IOException) { await Task.Delay(100) }
若 20 次仍失败：告警"文件仍被占用，合并可能失败"，仍尝试合并，失败则保留会话（不删账本）
```

**该点仍需真机验证**；R2（跨段播放器兼容性）按评审意见在 P2 验证。

---

## 6. 异常与边界处理

| 场景 | 处理 |
|---|---|
| **双开播放器，窗口 B 扫描到窗口 A 的活跃会话** | `session.lock` 试开失败 → 跳过，不改状态、不弹提示（第一轮评审 1） |
| 崩溃在段写入中 | 恢复时由 `SealRecoveredSegment` **物理截断**到 188 整数倍；损失最多 1 个 TS 包（第二轮评审 2） |
| 崩溃在账本写入中 | 原子写保证旧/新二选一；最坏丢失 5 秒统计，视频与字幕不丢 |
| 崩溃在合并中 | `status=finalizing` 且锁已释放 → 提示"重试合并"或"删除会话"；`.merging.tmp` 可覆盖 |
| 段文件被用户删除 | 合并抛 `SegmentMissingException`，UI 提示"片段缺失"，只留丢弃选项 |
| 续录频道不匹配 | `channelKey` 校验失败 → 禁用"续录"，保留"保存片段/丢弃" |
| 改源/临时自定义 M3U 后恢复 | 用账本 `channel` 快照直接启动，不依赖反查（第一轮评审 4） |
| **隔夜定时任务崩溃后恢复** | `Scan()` 不清动作；弹窗从 `originalPostAction` 显示原文案；仅"续录 + 显式勾选"保留（第二轮评审 1） |
| **PTS 回绕 / 离群跳变** | wrap-around 修正 + 墙钟 50% 区间校验；异常则回退墙钟并 Warn（第二轮评审 3） |
| **用户未开 MP4 转换但本机有 FFmpeg** | concat 输出 `-f mpegts .ts`，与单段行为一致（第二轮评审 4） |
| **网络断流** | 按 §2.2 直接 `Stop()` 结单并通知，不进入分段恢复；Q8 已确认 |
| **`finalPath` 已被用户另存占用** | 落盘前二次 `File.Exists` 检查，冲突则重新 `BuildOutputFilePath`，账本同步写回 |
| 磁盘空间不足 | 续录前检查 `已录字节数 + 500MB`；录制中沿用 `RecordingController.cs:368-380` 的 5 秒巡检停止逻辑 |
| 缓存目录降级到 `%TEMP%` | 账本在录像目录，不受影响 |
| 多个待恢复会话 | 逐个提示；不会自动合并 |
| 账本 `schemaVersion` 不匹配 | v1 只读兼容；≠2 拒绝自动续录，只保留"保存片段/丢弃" |
| 用户手动关掉恢复提示 | 会话保留，下次启动再次提示；不修改账本字段 |

---

## 7. 测试策略

### 7.1 必须新增的纯函数单测（不依赖 VLC / 网络）

| 测试类 | 用例 |
|---|---|
| `TsSegmentMergerTests` | 188 整数倍不截断；尾数 1/187/188/189 字节的截断；空段；段顺序错乱；单段直接 Move；段缺失抛异常；**物理截断调用 `SetLength` 的参数正确**；逐段 trim 调用次数 = 段数 |
| `TsPtsProbeTests` | 人工构造带 PCR/PTS 的 TS 包；首尾 PTS 差计算；**33-bit 回绕（`ptsEnd < ptsStart` 时 `+1<<33`）**；**离群值超墙钟 1.5 倍时回退 + Warn**；负差值回退；无 PCR 返回 null；90kHz 换算 |
| `SegmentSrtCombinerTests` | 单段不偏移；多段按 `videoDurationMs` 累加；`ptsSource=Fallback` 段用回退值；**新进程只写本段 SRT 不触碰历史段** |
| `FfmpegConcatRemuxerTests` | 清单格式；**`_convertToMp4=true` 输出 .mp4 / `false` 输出 `-f mpegts .ts`**；FFmpeg 不可用时返回 false；退出码非 0 时回退 |
| `RecordingSessionStoreTests` | 初始账本字段；原子写失败不留残文件；状态迁移；损坏 JSON；schemaVersion；`session.lock` 独占时 `TryOpenLock=false`；v1→v2 迁移；**`originalPostAction` 保留而 `postAction` 可独立清零** |
| `RecordingSessionRecoveryTests` | 扫描多个会话目录；锁占用跳过；状态判定；账本损坏归类；**`Scan()` 后 `postAction` 原值不变**；**`SealRecoveredSegment` 在续录/保存片段前被调用** |
| `RecordingServiceIntegrationTests` | `Playing` 即时写 `playingOffsetMs`；`finalPath` 二次冲突检查；**恢复分支末尾段的对齐/trim/PTS 均执行** |

### 7.2 集成测试

- 用本地 MiniServer 生成真实 TS，录 2 段后合并，用 `ffprobe` 校验时长与可解码（若本机有 FFmpeg）。
- 跨段拼接后的 PCR/PTS 连续性与 Windows 播放器兼容性真机验证，在 P2 完成。
- 双开播放器验证：A 录制中，B 启动不提示恢复。
- **PTS 回绕场景**：构造 PTS 接近 `2^33` 的 TS 段，验证字幕时间轴未炸。

### 7.3 回归

现有 165 个测试全部保持通过；`RecordingControllerTests`/`PlayerPanelTests` 中涉及录像状态的断言需复核。

---

## 8. 分阶段实施

| 阶段 | 内容 | 交付判据 |
|---|---|---|
| P1 | `RecordingSessionState` / `RecordingSessionStore`（含锁）/ `TsSegmentMerger` / `TsPtsProbe` / `SegmentSrtCombiner` / `FfmpegConcatRemuxer` + 全部纯函数单测 | 单测全绿；现有 165 测试不回归 |
| P2 | `RecordingService.Start/Stop` 改分段+逐段 trim+合并；`finalPath` 冲突检查；**R1（VLC 句柄）+ R2（跨段 PTS/播放器兼容性）真机验证**；容器跟随 ` _convertToMp4` 验证 | 手工录一段、停一次，产出与当前版本一致的 `.ts` + `.srt`；两段拼接用 Windows 播放器实测通过；关闭 MP4 转换时多段仍产出 `.ts` |
| P3 | 启动扫描 + 锁检测 + 恢复提示 UI（续录/保存片段/丢弃 + postAction 勾选）；**`SealRecoveredSegment` 前置** | 强杀进程后重启三分支各验证一次；双开验证 B 不误判 A；隔夜 postAction 仅在勾选续录时执行 |
| P4 | SRT 按段写 + PTS 偏移合并（含回绕处理）；FFmpeg concat 路径；定时 `postAction` 显式勾选衔接 | 续录后 SRT 时间连续；有 FFmpeg 时按用户设置产出 MP4 或 TS，均不花屏 |
| P5 | 文档与 README 更新；基线哈希刷新；旧账本 v1 兼容验证 | 文档与实现一致 |

**建议先做 P1+P2 并提交。** R2 真机验证已在 P2，避免最后才发现拼接方案不可用。

---

## 9. 风险

| 编号 | 风险 | 影响 | 缓解 |
|---|---|---|---|
| R1 | VLC `player.Stop()` 后文件句柄释放时间不确定 | 合并时文件被占用 → 失败 | §5.5 独占打开重试探测；失败时保留会话不删账本；P2 真机验证 |
| R2 | 跨段 PCR/PTS 跳变导致播放器时长错误 / FFmpeg 失败 | 拼接处花屏或时长错乱 | 逐段 trim + 物理截断；有 FFmpeg 优先 concat；无 FFmpeg 字节拼接并告警；**P2 真机验证** |
| R3 | 合并期间磁盘峰值约 2×（concat 路径更甚） | 空间不足时合并失败 | 续录前检查 `已录字节数 + 500MB`；合并失败保留会话 |
| R4 | 用户误以为会话目录里的分段是完整录像 | 体验困惑 | 目录以 `.` 开头隐藏；提示文案明确"完成后才会生成最终文件" |
| R5 | 扫描录像根目录的 IO 开销 | 目录文件多时启动变慢 | 只枚举顶层 `.iptv-session-*` 目录，不递归 |
| R6 | 双开误判（v0.2 已修） | 抢删他人正在录制的会话 | `session.lock` 独占 + 试开跳过；P3 验收 |
| R7 | 隔夜 `postAction` 误关机（v0.2 修法不完整，v0.3 修正） | 弹窗拿不到原文案或用户中午被关机 | `Scan()` 不清、双字段分离、决策分支显式处理；P3 验收 |
| R8 | PTS 回绕/离群值（v0.3 新增） | 字幕时间轴炸成负数或跳变 | wrap-around + 墙钟区间校验 + 回退 + Warn；单测覆盖 |

---

## 10. 待评审问题

| # | 问题 | 当前倾向 | 状态 |
|---|---|---|---|
| Q1 | 会话目录放录像目录还是 `%LOCALAPPDATA%`？ | **录像目录**（跟随文件、避免缓存降级问题）；扫描覆盖"当前配置目录 + 账本 `finalPath` 目录" | 待拍板 |
| Q2 | 是否允许"自动续录"？ | **不允许**，必须显式确认 | 待拍板 |
| Q3 | 跨频道续录是否允许？ | **禁止**（`channelKey` 校验） | 待拍板 |
| Q4 | FFmpeg concat 路径的优先级 | 有 FFmpeg 优先 concat，失败回退字节拼接；**输出容器跟随 `_convertToMp4`**（v0.3 修正） | 待拍板 |
| Q5 | 旧版本遗留的孤立 `.ts`（无账本）如何处理？ | **不处理** | 待拍板 |
| Q6 | 恢复提示用模态对话框还是状态栏通知？ | **模态**（重要决策，避免被忽略） | 待拍板 |
| Q7 | 会话完成后账本保留多久？ | **立即删除** | 待拍板 |
| Q8 | 网络断流是否也纳入分段恢复？ | **不纳入**，沿用现有直接结单（§2.2） | **评审已确认** |
| Q9 | `postAction` 清除策略 | 仅"续录 + 用户显式勾选"保留；清除动作在决策分支而非 `Scan()`（v0.3 修正） | **评审已确认** |

---

## 11. 附录：代码引用索引

- `src/IptvDesktop/Program.cs`
  - `:40` `Application.Run(new MainForm())`（无单实例 Mutex，会话锁的由来）
- `src/IptvDesktop/Services/RecordingService.cs`
  - `:8-15` `RecordingResult`
  - `:54` `RecordingEnded`
  - `:56-66` `ResolveSaveDirectory`
  - `:68-85` `BuildOutputFilePath`
  - `:87-144` `Start`
  - `:113` `:http-reconnect`（墙钟漂移来源）
  - `:115` `:sout-mux-caching=6000`（墙钟漂移来源）
  - `:146-168` `AppendSubtitle`
  - `:172-258` `Stop`
  - `:189,225-236` 墙钟时长与字幕 `shift`
  - `:260-267` `OnRecorderPlaying`（`playingOffset` 来源）
  - `:269-287` `OnRecorderError` / `OnRecorderEndReached`（断流直接结单）
  - `:381-462` `TrimLeadingAudioOnlyPrefix`
  - `:595-648` `TryRemuxToMp4`（-i joined.ts -c copy）
- `src/IptvDesktop/Controllers/RecordingController.cs`
  - `:64-79` `SetConvertToMp4`（concat 输出容器依据）
  - `:110-131` `StartScheduled`
  - `:133-164` `StartCore`
  - `:248-270` `OnRecordingEnded`
  - `:272-308` `FinalizeAndNotify`
  - `:331-360` `RefreshUi`（定时停录 + 磁盘巡检）
- `src/IptvDesktop/Models/ScheduledRecordTask.cs:11-24`
- `src/IptvDesktop/Services/ScheduledRecordStore.cs:54-116`
- `src/IptvDesktop/Services/CacheStore.cs:21-47`（缓存目录降级，本设计刻意避开）
