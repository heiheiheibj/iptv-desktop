# 时移回退检测与 EPG API Key 安全改造开发文档

> 状态：草案 v0.4（按第三轮审查意见修订，待开发）  
> 日期：2026-12-07  
> 适用项目：`d:/iptv` 桌面客户端 + 独立 EPG Flask API 服务  
> 文档性质：开发交接与审查规格。本文只定义实现要求，不代表代码已经完成。  
> 注意：EPG Flask 服务端不在本仓库中。除非用户另行指定，不要在 `d:/iptv` 下新建 `epg-api/` 代码目录。  
> 注意：Flask 服务端与桌面客户端是两个独立项目，验收标准必须分开（见第 25 节）。

**v0.4 相对 v0.3 的修订摘要（对应第三轮审查 11 项）：**

1. HLS 历史播放列表必须有绝对时间依据：优先 `#EXT-X-PROGRAM-DATE-TIME`，或源站明确协议/配置规则；仅有 `#EXTINF` 与分片顺序不得设置 `HistoricalPlaylistConfirmed = true`，最高 `Possible`（审查 1，高）。
2. DASH `Limited` 时只写 `DeclaredWindowSeconds`，`VerifiedWindowSeconds` 保持 `null`；明确仅支持 `SegmentTemplate+SegmentTimeline`、`SegmentTemplate+duration`、`SegmentList` 的覆盖判断，其他寻址退回 `Possible`/`Unknown`（审查 2）。
3. 定义 `/api/sources` 第一版访问机制：不作为公网 API，走服务器本地 CLI/独立本地入口；若保留 Flask 路由必须限定监听地址与访问方式（审查 3，高）。
4. 限流改为分钟与每日配额在**同一事务**内检查、任一超限即回滚、通过后才递增提交；超限审计在回滚后单独写；部署要求 SQLite ≥ 3.35.0（审查 4，高）。
5. 新增 §5.4 时移探测 URL 安全策略（SSRF 防护）：原始 URL 与每跳重定向分别检查、DNS 解析后校验实际连接 IP、禁止 loopback/link-local/元数据地址、私有网段需显式配置允许（审查 5，高）。
6. DVR URL 关键词匹配改为解析 Host/Path/Query 后匹配完整片段与独立参数名，大小写不敏感，禁止任意子串匹配（审查 6）。
7. 新增 `ManifestReadTruncated`；达到 256 KB 且未读完流时置 `true`，截断内容不得用于确认完整窗口或历史播放列表验证（审查 7）。
8. 收紧 `No`：历史请求 403/404 只在能确认参数、时间范围、鉴权均正确且源站明确表示不支持时使用；否则 `Possible`/`Unknown`（审查 8）。
9. 明确默认配额：`read` 10000/天、`refresh` 100/天；`quota_per_day` 不允许 NULL，`create` 不传时按 scope 填默认值，第一版不提供无限制（审查 9）。
10. 新增可信代理配置：默认用 TCP `remote_addr`，只有明确配置的可信代理才读取转发头，禁止信任任意 `X-Forwarded-For`（审查 10）。
11. 保留 `Vod`，但必须按 `Protocol`/`Features` 区分 HLS VOD 与 DASH static；不得仅凭 `Status == Vod` 推断完整点播内容（审查 11）。

> v0.2、v0.3 的所有修订全部保留。总原则：**时移检测宁可给出 `Unknown`，也不把未经验证的 DVR 能力显示成 `Yes`。** 第一版不下载历史 Segment，因此第一版不产生 `Yes`；这是探测范围与证据强度匹配的设计，不是功能缺陷。

---

## 0. 审核重点

请审核 AI 重点检查以下问题：

1. 时移检测是否会误判普通直播为可回看。
2. 时移检测是否会明显拖慢现有频道测活。
3. 时移结果缓存是否会被大量频道重复请求打爆源站。
4. API Key 方案是否真的降低“单个 Key 泄露后所有人都能抓数据”的风险。
5. `read` / `refresh` / `admin` 权限边界是否清晰，是否存在没有实际用途的 scope。
6. 旧版单 Key 迁移是否会导致现有客户端集体失效，同时不重新引入全局管理员权限。
7. 文档与现有 `docs/API-使用说明.md` 是否冲突；安全改造不得改变 API 的 JSON 响应结构。

---

## 1. 背景

当前 M3U 清单主要提供直播流地址。EPG API 可以补充节目表，但节目表本身不是视频回看源。

实际清单中存在少量带 DVR 特征的 URL，例如：

- `playlist_dvr.m3u8`
- `...?DVR=`
- `cdn-dvr...`
- `.../dvr/...`

这类地址可能支持一定范围内的直播时移回退，但不等同于运营商 IPTV 那种“按节目回看七天”。

**关键概念（审查 1、2、5）：** HLS Media Playlist 中存在历史分片只说明源站保留了分片窗口，不证明服务器允许通过历史分片 URL 获取内容，也不证明播放器能进行时间轴跳转。普通直播和 DVR 直播都可能保留最近几十分钟分片、都可能没有 `#EXT-X-ENDLIST`。RFC 8216 中的 `EVENT`、`VOD`、`ENDLIST` 定义的是播放列表的可追加性与结束状态，不是时移能力声明。

因此，本项目的 `TimeShiftProbeService` 定位为**轻量级能力初筛器**，不是完整 DVR 兼容性检测器。它只给证据等级，不承诺实际可回退。真正的 DVR 可能需要请求时传入开始/结束时间或专用历史播放列表参数，只请求原始 URL 永远发现不了这类能力，这是初筛器的已知边界，必须在 UI 与文档中说明。

同时，当前 EPG API 使用单一 `X-API-Key`。桌面客户端必须携带该 Key，因此 Key 泄露是必然风险。如果所有客户端共用一个 Key，一旦泄露，任何人都可以使用该 Key 调 API。

本改造包含两条线：

1. **客户端测活时顺便检测时移回退能力。**
2. **EPG API 从单 Key 变成可吊销、可限流、可分权限的 Key 体系。**

---

## 2. 目标与非目标

### 2.1 目标

- 在现有频道测活流程中增加“时移能力初筛”。
- 结论必须是**证据等级**：区分“已确认”“疑似”“未确认”“明确不支持”“点播/非直播”。
- 探测失败不得影响原有在线/离线判定。
- 探测结果可缓存、可展示、可复用，且不会打爆源站。
- EPG API 不再只依赖一个全局 Key；普通客户端只持有独立 `read` Key。
- 客户端 Key 至少做到：只读、可吊销、可限额、可追踪。
- 管理操作与普通只读接口分离，管理接口尽量不暴露在 HTTP 上。

### 2.2 非目标

本次不做以下能力：

- 不做真正的按节目点播回放。
- 不做本地录像后回看。
- 不给所有频道承诺“可回看 N 天”。
- 不修改 M3U 源本身。
- 不把 EPG 服务搬进桌面客户端。
- 不把 API Key 藏进代码里伪装成安全。
- 不遍历所有 Variant、不下载视频分片、不做完整 DVR 兼容性探测。
- 第一阶段不做 HMAC 请求签名，也不做 Key 管理网页/远程 Key 管理 API。

---

# 第一部分：时移回退检测

## 3. 术语

| 术语 | 含义 |
|---|---|
| 直播时移 | 从当前直播时间往前拖动到源站仍保留的片段 |
| 回看窗口 | 源站 playlist / MPD 中可回退的时间长度 |
| 证据等级 | 当前掌握的证据强度，不等同于“实际一定能回退播放” |
| HLS | `.m3u8` 播放列表 |
| DASH | `.mpd` 播放列表 |
| Master Playlist | HLS 多码率总列表，包含 `#EXT-X-STREAM-INF` |
| Media Playlist | HLS 实际分片列表，包含 `#EXTINF` |
| EVENT | HLS 播放列表可继续追加分片，但不承诺历史回退 |
| ENDLIST | 播放列表不再追加；可能是 VOD，也可能是已结束直播 |
| timeShiftBufferDepth | DASH 动态 MPD 声明的时间移位缓冲深度，是强证据但不是回放成功证明 |

---

## 4. 检测结果模型

### 4.1 枚举

保留 v0.1 的七种状态，但重新定义判定语义：

```text
TimeShiftStatus
  Unknown        无法确定；普通动态 HLS 有分片窗口也归此类
  NotApplicable  非 HTTP 源、离线、未在线，不适用
  No             有足够证据表明未检测到可用时移
  Possible       有 DVR 特征/声明，但尚未证实可回退
  Limited        已发现有限证据（含历史播放列表验证），但未验证历史媒体可访问
  Yes            仅历史 Segment 请求验证成功后才允许；本轮探测不产生该状态
  Vod            点播或静态播放列表，不承诺完整归档或回看天数；必须按 Protocol/Features 区分来源
```

**禁止事项：**

- 不能仅凭 `#EXTINF` 总时长、EVENT 类型或 ENDLIST 判定 `Yes`/`Limited`/`Vod`。
- 不能仅凭 URL 参数名（如 `starttime` / `endtime`）判定参数语义或历史时间段有效；参数名只能作为 `Possible` 证据。
- 不能仅凭 MPD 中 `timeShiftBufferDepth` 声明或 Segment 描述/URL 判定历史内容可访问；这些只能支撑 `Possible`/`Limited`。
- `Yes` 只允许由「历史 Segment 请求验证成功」产生；本轮探测明确不下载视频分片，因此第一版客户端不应出现 `Yes`。
- `No` 只在有明确否定证据时使用：源站明确声明无时移、MPD `timeShiftBufferDepth="PT0S"` 等。历史请求返回 403/404 只有在能确认请求参数、时间范围、鉴权均正确且源站响应明确表示“不支持时移”时才可作为否定证据；否则判 `Possible` 或 `Unknown`（超时或保留期过期不能证明不支持）。不能因为窗口短就判 `No`。
- `Vod` 不区分 HLS VOD 与 DASH static 的来源是内部枚举，调用方必须读取 `TimeShiftEvidence.Protocol` 与 `Features` 判断具体含义，不得仅凭 `Status == Vod` 推断完整点播内容。

### 4.2 展示文案

| 枚举 | UI 文案 |
|---|---|
| `Unknown` | 未确认时移 |
| `NotApplicable` | 不适用 |
| `No` | 未检测到时移 |
| `Possible` | 疑似时移（仅参数/声明，未证实） |
| `Limited` | 发现有限时移证据（约 N 分钟，历史媒体未验证） |
| `Yes` | 已验证历史媒体可访问（约 N 分钟/小时） |
| `Vod` | HLS 明确 VOD 显示“点播”；DASH static 显示“静态播放列表（非动态）” |

UI 对 `Unknown`/`Possible` 必须显示“未确认”含义；`Limited` 必须带“未验证播放”语义；不得让用户理解成“支持回看”。`Vod` 不得解释为“完整归档”，也不得显示回看天数。

### 4.3 `CheckResult` 建议新增字段

现有 `CheckResult` 只保存在线状态、延迟、HTTP 码、错误、检测时间。建议增加：

```text
TimeShiftStatus         TimeShiftStatus
TimeShiftWindowSeconds  long?
TimeShiftEvidence       TimeShiftEvidence
TimeShiftCheckedAtUtc   DateTimeOffset?
```

其中 `TimeShiftEvidence` 必须是**结构化对象**，不能是单一字符串：

```text
TimeShiftEvidence
  Protocol                     string    // hls | dash | url | none
  Features                     string[]  // 见下方取值表
  HasDvrUrlHint                bool      // URL 含 dvr/timeshift 等字样
  HasTimeParameterHint         bool      // URL 含 starttime/endtime 等参数名（只作弱证据）
  DeclaredWindowSeconds        long?     // 从 playlist 解析或 MPD 声明/结构覆盖推算的窗口，秒
  VerifiedWindowSeconds        long?     // 仅在历史播放列表实际验证成功后填写；否则必须为 null
  WindowSeconds                long?     // 兼容字段：等于 DeclaredWindowSeconds
  HistoricalPlaylistConfirmed  bool      // 轻量 GET 验证历史播放列表成功（HLS 需绝对时间依据）
  HistoricalSegmentVerified    bool      // 第一版恒 false：不请求、不验证视频 Segment
  ManifestReadTruncated        bool      // 达到 256 KB 上限且未读到响应流结尾
  Summary                      string    // 供 UI 展示的稳定短码串
```

必须区分「声明的时移窗口」与「验证可访问的历史窗口」：前者来自 playlist/MPD 解析或 MPD 结构覆盖推算，后者**只能**来自历史播放列表请求的实际响应。DASH 仅凭 `timeShiftBufferDepth` 与 Segment 覆盖范围判 `Limited` 时，`VerifiedWindowSeconds` 必须为 `null`；HLS/DASH 遵循同一字段语义。UI 显示窗口时必须说明是哪一种。

`Features` 允许值至少包括：

```text
m3u8-media-playlist
m3u8-master-variant
playlist-type-event
playlist-type-vod
endlist
ended-live
hls-window
dvr-url-hint
dvr-time-parameter
historical-playlist-confirmed
historical-segment-verified
program-date-time
manifest-truncated
mpd-dynamic
mpd-static
mpd-timeShiftBufferDepth
mpd-segments-present
mpd-segment-addressing-supported
mpd-segment-addressing-unsupported
negative-declaration
budget-exhausted
parse-failed
```

要求：

- 字段必须有默认值；`TimeShiftEvidence` 默认 `Protocol = "none"`、`Features = []`、`HasTimeParameterHint = false`、`HistoricalPlaylistConfirmed = false`、`HistoricalSegmentVerified = false`、`ManifestReadTruncated = false`、`VerifiedWindowSeconds = null`。
- 第一版禁止把 `HistoricalSegmentVerified` 置为 `true`；MPD 中出现 Segment URL/描述不等于验证过 Segment 可访问。
- 未验证历史播放列表时禁止填写 `VerifiedWindowSeconds`；`Limited` 的 MPD 结构推断只能写 `DeclaredWindowSeconds`。
- 旧 `checks.json` 缺少这些字段时必须能正常反序列化，不得影响现有测活结果。
- 新增字段不得影响 `Status`/`HttpCode`/`LatencyMs`。
- 只把实际影响请求结果的认证信息纳入证据/缓存指纹；不要把认证头明文、完整 Key、原始 URL 中的 Token 写入证据、缓存或日志。
- 判定规则集中在一个方法/配置中，开发 AI 不得在各处自行修改规则；`Features` 与 `Status` 的映射必须可单元测试。

---

## 5. 触发时机

### 5.1 集成位置

时移检测应在 `ChannelChecker.CheckOneAsync()` 中集成：

1. 先按现有逻辑完成 `HEAD` / `GET` 测活。
2. 只有在 `CheckStatus.Online` 时才做时移检测。
3. 时移检测失败时：
   - 不改变 `Status`；
   - 不改变 `HttpCode`；
   - 不改变 `LatencyMs`；
   - 只把 `TimeShiftStatus` 设置为 `Unknown`，或根据 URL 启发式设置为 `Possible`。

### 5.2 单频道复检

以下入口也应顺带使用时移检测：

- 批量测活；
- 播放某台时的单频道复检；
- 强制全量检测。

### 5.3 超时要求

v0.1 中“4 秒超时，只受用户取消 Token 控制”自相矛盾，改为：

```text
TimeShiftProbeTimeout = 4 秒（整个探测过程的总预算）
```

实现要求：

```csharp
using var linked = CancellationTokenSource.CreateLinkedTokenSource(userToken);
linked.CancelAfter(TimeSpan.FromSeconds(4));
```

- 这 4 秒覆盖：master playlist 请求、variant playlist 请求、所有重定向、读取与解析；不是每次 HTTP 请求各 4 秒。
- Master Playlist 需要抓两次，因此第二次请求必须复用同一 linked token，剩余预算不足时直接返回 `Unknown` + `budget-exhausted`，不得续时。
- 用户取消 Token 仍然生效；用户取消优先级高于 4 秒预算。
- 不复用测活阶段已经快耗尽的 timeout。
- 不因时移检测失败导致测活整体失败。

### 5.4 探测 URL 安全策略（SSRF 防护，审查 5）

时移探测会主动请求 M3U/MPD 中的 URL，并允许最多 5 次重定向；如果播放列表来源不可信，或被用户导入恶意清单，可能被用来探测本机/内网服务。因此必须对**每一次实际发起的请求**执行同一套检查：

- 检查范围：原始 URL、Master→Variant 的 URI、历史播放列表请求，以及**每一跳重定向目标**。不得只检查最初输入的 URL。
- 检查时机：先做字符串层面检查（scheme 只能是 http/https；禁止 userinfo 中夹带凭据），再做 DNS 解析，按解析出的实际 IP 判断目标类别；连接时必须复用已校验的 IP（例如通过自定义 `SocketsHttpHandler.ConnectCallback` 绑定到该 IP），避免“检查一个域名、连接另一个地址”的 DNS rebinding。
- 默认拒绝：loopback（`127.0.0.0/8`、`::1`）、link-local（`169.254.0.0/16`、`fe80::/10`）、unspecified（`0.0.0.0`、`::`）、云厂商元数据地址（如 `169.254.169.254`、`metadata.google.internal`）、以及明确列出的本机敏感服务端口。
- **不默认一刀切禁止 RFC1918 私有地址**：实际 IPTV 场景存在局域网源。提供显式配置 `TimeShiftAllowPrivateNetworks`（默认 `false`）与 `TimeShiftAllowedCidrs` 白名单；只有显式启用的网段才允许探测，配置变更需记录审计日志。
- 重定向目标重新执行完整检查（含 DNS 与实际 IP）；任一跳被拒绝则终止该次探测，结果记 `Unknown` 或 `Possible`（按 URL hint），不改变频道在线状态；日志只记录脱敏后的目标，不输出内部拓扑细节。
- 不允许通过探测功能访问本机敏感服务或云平台元数据地址，即使它们出现在合法播放列表的重定向链中。

---

## 6. 缓存设计

### 6.1 独立缓存文件

新增：

```text
timeshift.json
```

不把所有时移数据塞进 `checks.json`，原因：

- 时移能力比较稳定，不需要和 6 小时测活 TTL 同步；
- 多个频道可能共用同一个播放 URL；
- 独立缓存便于单独失效和调试；
- 不会污染原有测活数据。

### 6.2 缓存键与规范化边界

缓存键建议为：

```text
SHA256(cache_key_version + normalized_url + auth_fingerprint)
```

- `cache_key_version`：判定规则或数据结构变化时递增，使旧缓存自然失效。
- `normalized_url`：只做确定不会改变请求语义的规范化，例如 scheme/host 小写化；**禁止**对查询参数排序、删除参数、改变编码、补默认参数。带签名的 URL 必须原样参与实际请求。缓存键的规范化结果只用于键，不得改变实际请求 URL。
- `auth_fingerprint`：只纳入实际影响返回结果的头（如配置中显式使用的 `User-Agent`、`Referer`、`Authorization`），且只保存指纹哈希；不要把明文头或 URL 中的动态 Token 写进缓存文件。
- 若不同 `User-Agent`/`Referer` 会改变源站返回的播放列表，则它们应进入指纹；否则不进入，避免缓存碎片化。

### 6.3 分级 TTL

不再使用一刀切的 24 小时：

| 结果类型 | TTL |
|---|---|
| 已确认的时移证据（历史播放列表/历史分片已验证） | 24 小时 |
| 普通直播的初筛结果（未确认/疑似） | 6～12 小时 |
| 有 URL 提示但无法解析 | 1 小时 |
| 网络超时、HTTP 5xx、429 等临时错误 | 5～15 分钟 |
| 用户强制刷新 | 绕过读取，但仍受并发限制 |

目的：一个原本支持 DVR 的源站可能临时关闭 DVR，24 小时内一直显示“可时移”会过期；临时失败也不应长期固化。

缓存条目至少包含：

```text
key, schema_version, ruleset_version, status, window_seconds,
evidence, checked_at_utc, ttl_seconds, failure_kind
```

`failure_kind` 取值：`none` / `timeout` / `http_5xx` / `http_429` / `network` / `parse`。

### 6.4 并发保护（审查 7、9.3）

必须实现：

- **URL 级 SingleFlight**：同一缓存键同一时刻最多一个探测任务。其他频道等待并复用该任务结果，不重复请求。可用 `ConcurrentDictionary<string, Lazy<Task<TimeShiftProbeResult>>>`，任务结束后移除条目。
- 强制检测也必须受 SingleFlight 限制：先使旧缓存失效，再加入/复用同一键的在途任务，不能绕过去重。
- **独立并发信号量**：`TimeShiftProbeMaxConcurrency = 4`，只限制不同 URL 的探测，不占用原测活任务的 HTTP 请求资源。Full check 1000 个频道即使是 500 个不同 URL，时移探测并发也不得超过 4。
- 信号量在 SingleFlight 之后获取，确保同 URL 等待者不占槽位。
- 缓存写入：同目录临时文件 + 原子替换（`File.Move(temp, target, overwrite: true)`），禁止直接截断写目标文件。
- 读写缓存文件加进程内锁；跨进程场景由文件独占/重试策略兜底，不允许两个任务同时保存。

### 6.5 缓存损坏处理（审查 9.5）

必须覆盖：

- 文件不存在：按空缓存处理；
- JSON 损坏：丢弃整个缓存并重新探测，不能让频道测活失败；
- `schema_version` / `ruleset_version` 不匹配：丢弃对应条目或整份缓存；
- 写入中崩溃留下的半文件：临时文件 + 原子替换避免目标文件被破坏；若目标仍损坏则按损坏处理；
- 磁盘写入失败：跳过缓存写入，继续返回本次探测结果，不抛到测活流程；
- 损坏与跳过写入只写脱敏日志，不输出完整 URL/Key/认证头。

---

## 7. 静态预判规则

静态预判只提供弱证据，不能单独判定“支持时移”。

### 7.1 正向提示

URL 中出现以下片段时，设置 `HasDvrUrlHint = true`，并记入 `Features: dvr-url-hint`：

```text
dvr
timeshift
playlist_dvr
playlist-DVR
?DVR
&DVR
```

例如：

```text
https://example.com/live/playlist_dvr.m3u8
https://example.com/live/playlist.m3u8?DVR=
```

匹配规则（审查 6）：

- 不区分大小写；先解析 URL 为 Host、Path、Query 三部分，再分别匹配。
- 对 Path 只匹配完整路径片段（按 `/` 切分后的片段，如 `playlist_dvr.m3u8`、`dvr`），对 Query 只匹配**独立参数名/值**（如 `DVR=`、`timeshift=`）。
- **禁止**对整条 URL 做简单 `Contains("dvr")`：任意子字符串命中（如普通单词中的字符组合）不算有效证据。
- 这只是弱证据；严格匹配可减少无意义的 `Possible`。

**扩展证据：** 若 URL 带开始/结束时间参数或专用历史播放列表参数（如 `starttime`/`endtime`/`timeshift/` 等），设置 `HasTimeParameterHint = true` 并记 `dvr-time-parameter`。这仍是弱证据：**不能仅凭参数名推断语义、参数是否被服务器识别、对应时间段是否有效**，只能判 `Possible`；不得因为解析出窗口就升级。

### 7.2 负向规则

以下内容不能作为时移证据：

- 频道名称含 `Replay`；
- 台标 URL 含 `catchup`；
- M3U 分组名含 `Replay`；
- EPG 标题含 `Replay`。

原因：这些经常只是频道名称，不代表播放地址支持时移。

### 7.3 静态预判结果

| 情况 | 结果 |
|---|---|
| URL 有 DVR 提示，但 manifest 无法解析 | `Possible` |
| URL 无 DVR 提示，manifest 无法解析 | `Unknown` |
| URL 非 http/https | `NotApplicable` |

---

## 8. HLS 检测规则

### 8.1 请求要求（审查 4、8、9.2）

以下要求同时适用于 HLS 与 DASH 的 manifest 请求；URL 安全另受 §5.4 约束：

- 使用 `GET`，复用频道原有请求头；只请求 manifest，不下载视频分片。
- 使用 `HttpCompletionOption.ResponseHeadersRead` 流式读取；**禁止** `ReadAsStringAsync()` 后再截断。
- 实际读取字节数必须在流读取循环中硬限制为 256 KB（262144 字节）；服务端忽略 `Range` 或一直发送时也必须停止在 256 KB。
- 可发送 `Range: bytes=0-262143`，但不能依赖服务端遵守；收到 200 全量响应时按上条硬限制处理。
- 重定向上限 5 次：自动重定向时使用 `HttpClientHandler.MaxAutomaticRedirections = 5`；为执行「禁止 HTTPS→HTTP 降级、跨域不转发 `Authorization`」策略，建议设 `AllowAutoRedirect = false` 自行逐跳校验，最多跟随 5 跳。重定向后的响应仍受 256 KB 与总 4 秒预算约束；异常重定向循环不能无限跟随。
- 响应头读取完成超时与读取超时都纳入总预算；每次 `ReadAsync` 使用剩余预算派生的取消令牌，不能在单次请求上无限等待。
- 压缩响应按**解压后的实际读取字节**计数；必要时禁用自动解压并手动约束解压流，避免压缩炸弹。
- 检查 `Content-Type`（如 `application/vnd.apple.mpegurl`、`application/x-mpegURL`、`application/dash+xml`、`text/plain`），但只能作为提示，不能仅凭它判断格式；最终以 `#EXTM3U` / `<MPD` 根元素为准。
- 解析器必须只读前 256 KB 缓冲区，禁止 XML/HLS 解析器继续从网络流读取。
- 达到 256 KB 上限但尚未读到响应流结尾时，必须设置 `ManifestReadTruncated = true` 并记 `manifest-truncated`。被截断的 Manifest 只可用于提取已经完整读取的弱证据，不得用于确认完整窗口范围、不得设置 `HistoricalPlaylistConfirmed = true`，也不得把截断得到的窗口当作完整窗口写入 `VerifiedWindowSeconds`。

### 8.2 解析流程

```text
1. 从受限缓冲区读取文本，判断是否以 #EXTM3U 开头。
2. 如果是 Master Playlist：
   - 忽略 #EXT-X-I-FRAME-STREAM-INF 与纯音频 Variant；
   - 优先选择普通视频 Variant（有 BANDWIDTH/RESOLUTION 且非 I-FRAME）；
   - 只选一个最合适的 Variant；相对 URI 必须以该 Master Playlist **最终响应的 `RequestMessage.RequestUri`** 为基准解析（含 HTTP 重定向后的最终地址），不得始终用最初输入的 URL；再抓一次该 Media Playlist；
   - 选择失败时最多再尝试下一个，次数上限 2；
   - 所有尝试共享 §5.3 的总超时预算。
3. 如果是 Media Playlist：
   - 统计 #EXTINF 时长；
   - 读取 #EXT-X-PLAYLIST-TYPE；
   - 判断是否存在 #EXT-X-ENDLIST；
   - 计算窗口时长并写入结构化证据。
```

明确不做：不遍历所有码率、不为检测目的并发请求多个 Variant、不把 Variant 失效传播为频道离线。

### 8.3 HLS 判定表（审查 1、2、5）

| 证据 | 结果 | 说明 |
|---|---|---|
| `#EXT-X-PLAYLIST-TYPE:VOD` | `Vod` | 明确声明点播 |
| `#EXT-X-PLAYLIST-TYPE:EVENT`，无历史验证 | `Unknown` 或 `Possible` | EVENT 只代表列表可追加；有 DVR 特征→`Possible`，否则 `Unknown` |
| 无 `ENDLIST` 的普通动态直播（任何 `#EXTINF` 窗口长度） | `Unknown` | 分片窗口只记为 `DeclaredWindowSeconds`；有 DVR 特征→`Possible` |
| URL 有 DVR 字样（`dvr` / `timeshift` / `playlist_dvr`，按 7.1 匹配规则） | `Possible` | 只说明命名特征 |
| URL 有开始/结束时间参数（`starttime` / `endtime` 等） | `Possible` | 不能仅凭参数名推断语义、服务器是否识别、时间段是否有效 |
| 参数机制有明确文档，但未验证返回结果 | `Possible` | 文档只证明机制存在，不证明该频道实际可用 |
| 请求参数后，返回可验证历史时间段的播放列表（成功条件见 8.5） | `Limited` | 记 `HistoricalPlaylistConfirmed = true` 与 `VerifiedWindowSeconds` |
| 响应合法但缺乏绝对时间依据（无 `PROGRAM-DATE-TIME` 且无明确映射规则） | `Possible` | 不得设置 `HistoricalPlaylistConfirmed = true` |
| 响应在 256 KB 处被截断（`ManifestReadTruncated = true`） | 最高 `Possible` | 不得确认完整窗口或历史播放列表验证成功 |
| 历史播放列表中的历史分片也验证可访问 | `Yes` / `Limited` | 需要单独的历史 Segment 请求验证；本轮不做，字段保持 `false` |
| 有 `ENDLIST` 且 `PLAYLIST-TYPE:VOD` | `Vod` | 明确声明，记 `Protocol=hls` + `playlist-type-vod` |
| 有 `ENDLIST`，但没有 `PLAYLIST-TYPE` | `Unknown` | 已结束的直播不是点播；记 `ended-live`，不得判 `Vod` |
| 有明确否定证据（见 4.1） | `No` | 源站明确声明无时移等；历史请求 403/404 需确认参数/时间/鉴权均正确且源站明确表示不支持，否则 `Possible`/`Unknown` |
| 无法解析，URL 有 DVR 提示 | `Possible` | |
| 无法解析，URL 无 DVR 提示 | `Unknown` | |

**窗口阈值不得用于 `Yes`。** 参数 + 窗口长度最多把状态提升到 `Possible`；`Limited` 需要历史播放列表验证成功；`Yes` 需要历史 Segment 可访问验证成功（本轮不实现）。`HistoricalPlaylistConfirmed` 只代表“轻量 GET 拿到了对应时间段的播放列表”，不等于完整播放兼容性测试。

### 8.4 窗口计算

HLS 中：

```text
TimeShiftWindowSeconds ≈ sum(all #EXTINF durations)
```

要求：

- `#EXTINF:30.000` 要支持小数；
- 结果向下取整到秒，写入 `TimeShiftEvidence.DeclaredWindowSeconds`，兼容字段 `WindowSeconds` 取同值；
- 最多统计前 256 KB 内出现的分片；
- 窗口是证据，不是结论：普通直播即使统计出 30 分钟也只记录，不改变 `Unknown` 状态；参数 + 窗口同样不得触发 `Yes`；
- 不能把分片下载链接当成视频内容访问。

### 8.5 历史播放列表验证边界

第一版**唯一的增强验证**是历史播放列表轻量 GET，不下载视频分片：

- 参数名、时间格式、时间范围必须来自频道配置、白名单或源站明确文档；**禁止让开发 AI 或程序猜测各家 DVR 参数**。没有明确依据时只记 `Possible`，不发起历史请求。
- **必须有可验证的绝对时间依据**：优先使用 `#EXT-X-PROGRAM-DATE-TIME`，根据分片的时间戳判断其覆盖的绝对时间范围；若源站使用其他时间映射机制，必须有明确的协议文档或频道配置规则支持。仅有 `#EXTINF` 时长和分片顺序无法确定分片对应的绝对历史时间，**不得设置 `HistoricalPlaylistConfirmed = true`，状态最高为 `Possible`**。
- 成功条件同时满足：HTTP 200；响应是符合预期的 `#EXTM3U` 播放列表；响应来自带参数的历史请求而非原始 URL；`ManifestReadTruncated = false`；根据上述绝对时间依据可确认分片时间范围覆盖请求的历史时间段；请求在 4 秒总预算内完成且读取不超过 256 KB。
- 成功时设置 `HistoricalPlaylistConfirmed = true` 并记 `program-date-time`（或配置规则标识）、写入 `VerifiedWindowSeconds`、状态最高为 `Limited`；失败按临时错误缓存（5～15 分钟），不改变在线状态。HTTP 200 + 合法 m3u8 但时间无法核对时按失败处理，不视为验证成功。
- 历史 Segment：第一版**不请求、不下载、不验证**，`HistoricalSegmentVerified` 恒为 `false`；MPD/playlist 中出现 Segment URL 不得置 `true`。后续若要增加，必须是有严格读取上限的独立请求，并在文档中明确验证范围。
- 边界声明：历史播放列表验证只能证明源站返回了对应时间段的列表，不能证明历史媒体文件实际存在、未过期、服务器允许访问或播放器能解码回退。

---

## 9. DASH 检测规则

### 9.1 请求要求

- 同样受第 8.1 节全部约束（流式读取、256 KB、重定向、压缩、总 4 秒预算）。
- 复用频道请求头。
- 使用 `XmlReader` 解析受限缓冲区，设置 `DtdProcessing = Prohibit`、`XmlResolver = null`、`MaxCharactersInDocument = 262144`，做异常处理；禁止 `XDocument.Load(url)` 让解析器直接读网络流。

### 9.2 解析字段

DASH 关键字段：

```xml
<MPD type="dynamic" timeShiftBufferDepth="PT2H" availabilityStartTime="...">
```

要求：

- XML 解析时允许命名空间，但按 LocalName 匹配；
- 读取 `MPD.type`、`MPD.timeShiftBufferDepth`、`MPD.availabilityStartTime`；
- ISO 8601 duration 用 `XmlConvert.ToTimeSpan()` 解析；
- 检查 MPD 中 Period/SegmentTimeline/SegmentTemplate 是否实际覆盖声明的窗口；
- 可用窗口应综合 `availabilityStartTime`、`timeShiftBufferDepth` 与 Period 边界估算，不能只看单个属性。

**Segment 寻址支持范围（审查 2）：** 只有以下形式参与“Segment 时间范围覆盖声明窗口”的推断：

| 寻址形式 | 处理 |
|---|---|
| `SegmentTemplate` + `SegmentTimeline` | 支持，按 timeline 时间范围判断覆盖 |
| `SegmentTemplate` + `duration`（含 `startNumber`） | 支持，按 duration/序号推算时间范围 |
| `SegmentList` | 支持，按 SegmentURL 时间范围判断覆盖 |

其他形式（如仅 `SegmentBase` 的单段表示、无法解析时间轴的自定义寻址、本轮未实现的寻址）**不得用来判定覆盖不足，也不得据此判 `No`**；应记 `mpd-segment-addressing-unsupported`，状态退回 `Possible` 或 `Unknown`。支持的寻址记 `mpd-segment-addressing-supported`。

### 9.3 DASH 判定表（审查 6）

| MPD 证据 | 结果 | 说明 |
|---|---|---|
| `type="dynamic"` + `timeShiftBufferDepth` | `Possible` | 声明的时移窗口，不等于可访问 |
| 上述 + 受支持寻址形式的 Segment 时间范围覆盖声明窗口 | `Limited` | 声明与结构一致，但未验证媒体实际可访问；只写 `DeclaredWindowSeconds`，`VerifiedWindowSeconds = null` |
| 历史 Segment 请求验证成功 | `Yes` / `Limited` | 本轮不请求 Segment，字段保持 `false`，不产生 `Yes` |
| `type="static"` | `Vod` | 仅表示静态播放列表；UI 显示“静态播放列表（非动态）”，不得解释为完整归档或回看天数 |
| `type="dynamic"` 但没有 `timeShiftBufferDepth` | `Unknown` | 不得视为不支持时移 |
| `timeShiftBufferDepth="PT0S"` 等明确否定声明 | `No` | |
| XML 解析失败，URL 有 DVR 提示 | `Possible` | |
| XML 解析失败，URL 无 DVR 提示 | `Unknown` | |

**必须区分「声明的时移窗口」与「验证可访问的历史窗口」。** MPD 中存在 Segment 描述/URL 不代表媒体文件实际存在、服务器允许请求、Segment 未过期或播放器能解码回退。第 9.2 节的 `availabilityStartTime`、Period/Segment 覆盖检查只用于把状态从 `Possible` 提升到 `Limited`，此时 `VerifiedWindowSeconds` 必须为 `null`；只有实际请求并验证历史播放列表后才允许填写 `VerifiedWindowSeconds`。若不做历史 Segment 请求，不要使用“已确认可时移”的表述。

`Vod` 的 HLS/DASH 来源必须按 `TimeShiftEvidence.Protocol` 与 `Features` 区分（见 4.1），不得只看 `Status`。

---

## 10. UI 展示要求

### 10.1 频道详情弹窗

在频道详情里增加：

```text
时移状态：有限时移证据（声明约 2 小时，历史媒体未验证）
时移证据：mpd-timeShiftBufferDepth, mpd-segments-present
检测时间：2026-12-07 12:34:56
```

未知/疑似时显示：

```text
时移状态：未确认时移（源站仅保留最近 N 分钟分片，不能保证可回退）
时移状态：疑似时移（仅 URL 特征，未证实）
```

不得显示“可回看 N 天”之类承诺。

### 10.2 测活状态提示

状态栏不强制改文案，避免影响现有测活统计。  
但频道状态 Tooltip 可以追加：

```text
时移：有限时移（约 18 分钟，未证实）
```

### 10.3 不做的 UI

本次不做：

- 时不移频道过滤按钮；
- 按回看窗口排序；
- 直接播放历史片段；
- 在节目表中生成回看链接。

这些等检测数据准确后再做。

---

## 11. 时移检测验收标准

实现完成后应满足：

1. 普通 HLS 直播有 30 分钟分片窗口，仍判 `Unknown`，不得判 `Yes`。
2. `#EXT-X-PLAYLIST-TYPE:EVENT` 的普通直播不直接判 `Yes`。
3. 有 `ENDLIST` 但没有 `PLAYLIST-TYPE` 的已结束直播判 `Unknown`，不得判 `Vod`。
4. `#EXT-X-PLAYLIST-TYPE:VOD` 判 `Vod`；DASH static 的 UI 文案为“静态播放列表”，不显示“完整归档”。
5. HLS URL 含 `dvr` 字样、含 `starttime`/`endtime` 参数、参数有文档但未验证，一律判 `Possible`；参数 + 窗口长度不得判 `Yes`。
6. HLS 历史播放列表轻量 GET 验证成功判 `Limited`；本轮未做历史 Segment 验证时不得判 `Yes`；若只有 `#EXTINF`/分片顺序、无绝对时间依据，则判 `Possible` 且 `HistoricalPlaylistConfirmed = false`；读取在 256 KB 处截断时 `ManifestReadTruncated = true`，不得确认完整窗口或历史播放列表验证成功。
7. DASH `dynamic` + `timeShiftBufferDepth` 判 `Possible`；受支持寻址形式的 Segment 时间范围覆盖才判 `Limited`，且 `VerifiedWindowSeconds = null`；不请求历史 Segment 时不判 `Yes`。
8. DASH `dynamic` 无 `timeShiftBufferDepth` 判 `Unknown`，不得判 `No`；`PT0S` 判 `No`。
9. 仅 URL 含 `dvr` 且 manifest 无法解析时判 `Possible`。
10. 时移检测失败不改变 `CheckStatus.Online`、`HttpCode`、`LatencyMs`。
11. 不下载视频分片；`HistoricalSegmentVerified` 恒为 `false`；MPD 中出现 Segment URL 不得置 `true`。
12. Master Playlist 不遍历所有 Variant；相对 Variant URI 以最终响应 URL 为基准解析。
13. 服务端忽略 `Range` 时实际读取仍不超过 256 KB；压缩响应解压后也不超过 256 KB。
14. 4 秒是整个探测过程总预算；Master 两次请求合计不超时。
15. 重定向不超过 5 次、不降级 HTTPS→HTTP、跨域不转发 `Authorization`。
16. 100 个频道共用一个 URL 只发起一次实际探测；100 个不同 URL 并发探测不超过 4。
17. 缓存 JSON 损坏自动恢复，不影响测活；强制检测不重复并发请求。
18. SSRF 防护：loopback/link-local/元数据地址被拒绝；重定向目标重新检查；DNS 解析后的实际 IP 被校验；默认禁止私有网段，显式配置后才允许。
19. DVR URL 关键词按 Host/Path/Query 的完整片段匹配，不出现任意子串误匹配。
20. 完整验收矩阵见第 26 节。

---

# 第二部分：EPG API Key 安全改造

## 12. 威胁模型

前提是：

```text
桌面客户端里的 Key 一定会泄露。
```

泄露来源包括：

- 配置文件被复制；
- 抓包；
- 逆向客户端；
- 截图/日志误发；
- 文档写了真实 Key。

因此目标不是“绝对不泄露”，而是：

```text
泄露后可以吊销、可以限流、可以追踪、不会拖垮整个服务。
```

---

## 13. 权限设计

### 13.1 Key 类型与接口白名单（审查 3、4、11、15）

第一版只保留三种 scope，删除无实际用途的 `key_admin`：

| scope | 第一版是否签发 | 允许接口 |
|---|---|---|
| `read` | 是，每客户端独立 Key | `/api/channels`、`/api/epg`、`/api/now` |
| `refresh` | 是，独立定时 Key | 仅 `POST /api/refresh` |
| `admin` | **否**，第一版不签发 admin API Key | 仅本地运维/独立运维入口，见下方白名单 |

采用接口白名单，不允许“admin 默认拥有全部权限”：

| 接口 | `read` | `refresh` | `admin` |
|---|---|---|---|
| `GET /api/channels` | 允许 | 拒绝 | 按需 |
| `GET /api/epg` | 允许 | 拒绝 | 按需 |
| `GET /api/now` | 允许 | 拒绝 | 按需 |
| `POST /api/refresh` | 拒绝 | 允许 | 按需 |
| `GET /api/sources` | 拒绝 | 拒绝 | 允许（仅本地运维/独立入口） |

要点：

- Key 管理通过服务器本地 `manage_keys.py` 执行，依赖服务器操作系统账户权限，**不依赖 API Key**；第一版不提供 Key 管理网页或远程 Key 管理 API。
- 因此不需要 `key_admin` scope，也不需要 `epg_key_admin_` 前缀的 Key；创建它会得到一把没有任何接口可调用的 Key。
- `admin` 仅作为 schema/白名单中保留的运维标记；第一版不签发 admin Key，`/api/sources` 优先只允许本地运维或独立运维入口访问，不作为普通 HTTP 接口开放。
- 即使将来开放 HTTP 管理接口，也必须单独鉴权、单独审计，不与 `/api/refresh` 混在一起。

### 13.2 普通客户端

普通桌面客户端只发 `read` Key。

普通客户端不得拥有：

- `POST /api/refresh` 权限；
- Key 管理权限；
- 修改数据源权限。

### 13.3 Web 页面（审查 16）

`https://iptvepg.8x86.com/` 的网页继续采用“用户手动输入 Key，浏览器 localStorage 保存”的方式，但：

- 页面只允许使用 `read` Key，绝不接受 `refresh` / `admin` Key；
- 页面不得内置默认真实 Key；
- 文档示例不得出现真实 Key，统一使用 `YOUR_API_KEY`；
- 必须配置严格 Content-Security-Policy；
- 不加载不必要的第三方 JavaScript；
- 避免把不可信 HTML 直接插入页面（XSS 可直接读 localStorage）；
- 提供“清除本地 Key”的操作；
- 跨域时必须检查 CORS 配置，禁止 `Access-Control-Allow-Origin: *` 配合认证请求；只允许明确的受信任 Origin；
- 明确告知用户：localStorage 存 Key 仍存在 XSS 风险，仅适合 `read` Key。

### 13.4 `/api/sources` 权限（审查 15）

审查已核对 `docs/API-使用说明.md` 的实际响应示例：该接口返回项包含上游源站 `url`（如 `https://epg.pw/xmltv/epg_CN.xml.gz`）、内部 `error` 详情、`source_id`、`enabled`、`interval_minutes` 等字段。这些属于内部配置与错误详情，不是单纯状态，因此**不能在未检查/未过滤前开放给 `read`**。

第一版处理（审查 3）：

- **`/api/sources` 不作为公网 API 开放。** 第一版不签发 admin API Key，也不把它列入 `read` / `refresh` 可用接口；“仅 admin 可访问”不是可实施的访问机制。
- 实际访问方式二选一，必须在部署配置中明确写出：
  1. **本地 CLI**（推荐）：运维通过服务器本地命令读取数据源状态，不经 HTTP；
  2. **独立本地 HTTP 运维入口**：Flask 额外监听 `127.0.0.1` 的独立端口或独立 app，只在服务器本地可达；公网反向代理必须对该路径/端口返回 404 或不转发，不能只依赖 scope 判断。
- 若保留公网 Flask 路由 `/api/sources`，必须在服务端配置中明确其监听地址与访问限制，并说明与 17.1 全量鉴权的关系；第一版默认移除该公网路由。
- 若确需向只读客户端开放，必须先过滤响应字段，只保留类似 `{name, status, last_update}` 的安全字段，不得包含上游 URL、内部错误详情、文件路径、认证信息、数据库/服务器内部状态；且需单独评审后改白名单。
- 本地 HTTP 入口若经过反向代理，不得无条件信任 `X-Forwarded-For` 等转发头（见 17.4）；改造前后必须核对真实 JSON 响应，不能仅依据文档示例推断。

---

## 14. Key 格式（审查 12、17）

建议格式：

```text
epg_read_<base64url(32 random bytes)>
epg_refresh_<base64url(32 random bytes)>
```

第一版只生成前两种。`epg_admin_<...>` 格式仅作为 schema 预留，第一版不签发；**不生成 `epg_key_admin_` 前缀的 Key**。

要求：

- 32 随机字节约 256 bit 熵，足够；必须使用密码学安全随机数生成。
- 服务端只保存 Hash，不明文保存完整 Key。
- 日志只记录 `key_prefix`（例如 `epg_read_abcd1234efgh`），不得记录完整 Key、原始 URL 中的动态 Token 或认证头明文。
- `key_prefix` **不是身份标识**，只用于日志检索和 CLI 展示；鉴权必须按完整 Key 计算出的 Hash 查表。
- `hmac.compare_digest` 只在应用层直接比较两个 Hash/签名时使用；按 Hash 查询数据库索引即可完成查找，不需要对每个请求额外做常量时间字符串比较，也不要求为此放弃索引。
- 撤销与禁用语义必须统一：
  - `enabled = 0`：临时禁用，可重新启用；
  - `revoked_at` 非空：永久吊销，禁止重新启用，CLI 的 `enable` 必须拒绝；
  - 两者同时存在时以 `revoked_at` 优先。

### 14.1 Hash 规则

```text
key_hash = HMAC_SHA256(EPG_KEY_PEPPER, raw_key)
```

- `EPG_KEY_PEPPER` 必须独立生成的高强度随机秘密，从环境变量读取，不写进代码库。
- 不得与数据库文件放在同一目录；建议由部署流程注入，数据库备份不附带 Pepper。
- Pepper 丢失后现有 Key 将无法验证，必须重新签发全部 Key。
- Pepper 轮换必须设计迁移机制：过渡期允许用新旧两个 Pepper 分别计算 Hash 并查表，确认全部 Key 迁移后移除旧 Pepper；不能用「改环境变量后所有客户端立即失效」的方式上线。

---

## 15. 数据库表

建议新增/调整：

```sql
CREATE TABLE IF NOT EXISTS api_keys (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    key_prefix TEXT NOT NULL,
    key_hash TEXT NOT NULL UNIQUE,
    scope TEXT NOT NULL CHECK(scope IN ('read', 'refresh', 'admin')),
    enabled INTEGER NOT NULL DEFAULT 1,
    expires_at TEXT,
    quota_per_day INTEGER NOT NULL,
    used_day TEXT NOT NULL DEFAULT '',
    used_count INTEGER NOT NULL DEFAULT 0,
    ip_allowlist TEXT NOT NULL DEFAULT '',
    last_used_at TEXT,
    revoked_at TEXT,
    created_at TEXT
);

CREATE TABLE IF NOT EXISTS api_key_events (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    key_id TEXT NOT NULL,
    event_type TEXT NOT NULL,
    ip TEXT NOT NULL DEFAULT '',
    user_agent TEXT NOT NULL DEFAULT '',
    detail TEXT NOT NULL DEFAULT '',
    created_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS api_key_counters (
    key_id TEXT NOT NULL,
    kind TEXT NOT NULL CHECK(kind IN ('minute', 'day')),
    window_start TEXT NOT NULL,
    count INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (key_id, kind, window_start)
);
```

配额默认值（审查 9）：

- `read` 默认 `10000` 次/天，`refresh` 默认 `100` 次/天；`manage_keys.py create` 不传 `--quota-per-day` 时**必须按 scope 自动填入默认值**，不能留空。
- `quota_per_day` 不允许 NULL；第一版不提供“无限制”配额，若将来需要必须显式管理员配置并单独评审。
- 已有数据的迁移：升级时若发现 NULL，按该 Key 的 scope 回填默认值后再加 NOT NULL 约束。

说明：

- 时间统一用 UTC ISO-8601 字符串；`used_day`/窗口按 UTC 日期或明确约定的时区，必须全局一致。
- `ip_allowlist` 为空表示不限制 IP。
- `api_key_events` 至少记录 `created`、`disabled`、`enabled`、`revoked`、`rate_limited`；`detail` 可记录接口路径，但不得记录完整 Key、Token 或原始查询串中的敏感值。
- `api_key_counters` 是限流/配额的共享计数来源；`used_day`/`used_count` 只作为展示用镜像，必须原子更新，不能简单读-改-写。

---

## 16. Key 管理 CLI

建议提供 `manage_keys.py`，**只在服务器本地/SSH 执行**：

```bash
python manage_keys.py create --scope read --name "desktop-001"
python manage_keys.py create --scope read --name "desktop-002" --quota-per-day 10000 --expires 2027-12-31
python manage_keys.py create --scope refresh --name "timer-refresh"

python manage_keys.py list
python manage_keys.py revoke <key_id>
python manage_keys.py enable <key_id>
python manage_keys.py disable <key_id>
```

要求：

- `create` 成功后只打印一次完整 Key；
- `list` 只能显示 `key_prefix`，不能显示完整 Key；
- `revoke` 后该 Key 立即失效；`enable` 对 `revoked_at` 非空的 Key 必须拒绝；
- 删除 Key 不做物理删除，优先标记 `revoked_at`；
- 不提供 HTTP Key 管理接口（第一版）；CLI 靠服务器 OS 账户权限控制，不需要 API Key，也不签发 `key_admin` / `admin` Key。
- `create --scope admin` 在第一版应拒绝执行（除非后续明确开放独立运维入口并另行评审）。

---

## 17. 鉴权中间件

所有 `/api/*` **实际业务请求**必须经过统一鉴权中间件；`OPTIONS` 预检请求按 17.0 单独处理。

### 17.0 CORS 预检（审查 9）

浏览器跨域发送自定义 `X-API-Key` 头时会先发 `OPTIONS` 预检。若预检也要求 API Key，浏览器会在真正 GET 前被拦截。

- `OPTIONS /api/*`：由独立 CORS 层处理，**不要求 API Key**，但必须校验 `Origin` 在受信任白名单中，并严格限制 `Access-Control-Allow-Methods`（仅实际使用的 GET/POST）与 `Access-Control-Allow-Headers`（仅 `Content-Type`、`X-API-Key` 等必要头）。
- 不允许 `Access-Control-Allow-Origin: *` 配合认证请求；不允许反射任意 `Origin`。
- 预检通过后返回 204/200，**不进入业务接口逻辑**；所有实际 GET/POST 仍按 17.1 完整鉴权。
- 预检不计入 Key 配额与限流计数，但要记录脱敏日志用于排查。

### 17.1 处理顺序

```text
1. 读取 X-API-Key 请求头（不接受 URL 查询参数）。
2. 缺失 → 401 {"error":"unauthorized"}
3. 计算 key_hash = HMAC_SHA256(EPG_KEY_PEPPER, raw_key)。
4. 按 key_hash 查 api_keys 表（走唯一索引）。
5. 未找到 → 401。
6. enabled=0 或 revoked_at 非空 → 401。
7. expires_at 已过期 → 401。
8. 按 13.1 接口白名单检查 scope 与 Method 是否匹配，不匹配 → 403 {"error":"forbidden"}
9. 按 17.4 取得客户端 IP；不在白名单 → 403。
10. 在**同一事务**内检查每分钟限流与每日配额（见 18.1）：任一超限则回滚、不递增计数 → 429 {"error":"rate limited"} + Retry-After；事务回滚后单独写 429 审计事件。
11. 两项均未超限：原子递增两个计数并提交，更新 last_used_at。
12. 放入 request.api_key，继续接口逻辑。
```

### 17.2 状态码

| 状态码 | 含义 |
|---|---|
| 401 | Key 缺失、错误、过期、吊销 |
| 403 | Key 有效但无权限（含 `/api/sources`） |
| 429 | 超过限流或配额；响应头带 `Retry-After`（秒） |
| 500 | 服务内部错误 |

### 17.3 禁止事项

- 不允许通过 URL 查询参数传 Key。
- 不允许把完整 Key、原始 URL 中的 Token、认证头明文写进日志。
- 不允许所有接口共用 `admin` 权限；第一版不签发 admin API Key，`admin` 只用于白名单中的本地运维入口。
- 不允许 `/api/refresh` 用 `read` Key 调用；不允许任何普通 Key 调 `/api/sources`。
- 不允许出现 `key_admin` scope 或 `epg_key_admin_` 前缀的 Key。
- 不允许旧 Key 通过迁移机制获得 `admin` / `refresh` 权限（见 §19）。

### 17.4 客户端 IP 与可信代理（审查 10）

IP 白名单（15 节）取值规则：

- 默认只使用 TCP 连接的 `remote_addr`；不使用任何客户端自报的 `X-Forwarded-For` / `X-Real-IP`。
- 只有当部署配置中**明确列出可信反向代理**时，才允许从代理添加的转发头中取客户端 IP；可信代理列表由配置指定（IP/CIDR），并在日志中记录使用的来源。
- 非可信来源提交的转发头必须忽略；不得用转发头内容做鉴权或绕过 IP 白名单。
- 本地运维入口（13.4）同样遵循该规则；不能因为走本机反向代理就无条件信任转发头。
- 若无法确定真实客户端 IP（如多层代理且未完整配置），按不匹配处理（403），不要默认放行。

---

## 18. 限流策略（审查 13、14）

### 18.1 每分钟请求数

初始值（不是容量结论，上线后按日志调整）：

```text
read：60 次/分钟
refresh：2 次/分钟
admin：120 次/分钟（第一版无 admin API Key，仅运维入口预留）
```

**窗口口径：固定窗口，不是滑动窗口。** `api_key_counters` 按 `(key_id, kind, window_start)` 分桶，`window_start` 为对齐到分钟/日的 UTC 时间；`Retry-After` 为到当前窗口结束的秒数。不要把它描述成精确滑动窗口。

**部署要求：SQLite ≥ 3.35.0**（`INSERT ... RETURNING` 自该版本起可用）。部署前必须检查服务端实际 SQLite 版本，低于要求则拒绝启动或在部署文档中明确改用不使用 RETURNING 的等效写法。

实现要求：

- **单实例部署**：使用 SQLite 共享计数。每分钟限流与每日配额**必须在同一原子事务中一起检查**，流程固定为：
  1. `BEGIN IMMEDIATE` 开启写事务；
  2. 读取当前分钟计数与每日计数（不存在按 0 处理），不先递增；
  3. 任一条件超限 → **回滚事务**，两个计数都不递增，返回 429 + `Retry-After`；回滚后单独写 `api_key_events` 的 429 审计事件（不进限流事务）；
  4. 两项均未超限 → 原子递增两个计数（`INSERT ... ON CONFLICT DO UPDATE SET count = count + 1`，可用 `RETURNING count` 取值）并提交；
  5. 提交成功后才进入业务接口逻辑。
- 不允许“分钟计数已递增、随后发现每日配额超限”的半提交状态；这是明确禁止的。
- 配置合理 `busy_timeout`（如 5000ms），对 `SQLITE_BUSY` 做有限次数重试（如 3 次、带小抖动）；重试必须在整个事务层面重来，不是只重试单条 UPSERT。
- 仅靠 `INSERT ... ON CONFLICT DO UPDATE` 的原子递增不能自动避免「先读 59 → 两请求都判断未超 → 都递增到 61」的竞争，必须依赖事务隔离与回滚。
- 定期清理过期的 `api_key_counters` 记录（保留期大于最长窗口即可，例如 2 天），避免表无限增长。
- **多实例部署**：使用 Redis 等共享限流存储（同一套固定窗口规则，同样在同一原子操作中检查两个计数），不依赖本地内存；Gunicorn 多 worker、多进程、重启、多服务器都不能各自维护计数器（4 worker 可把 60/分钟放大到 240/分钟）。
- 必须有多 worker 并发测试：同一 Key 并发请求下最终计数不超过阈值；特别验证“分钟未超但每日已超”时分钟计数不增加。

### 18.2 每日配额

按 `api_keys.quota_per_day` 控制，初始值：

```text
read：10000 次/天
refresh：100 次/天
admin：50000 次/天（第一版无 admin API Key，仅预留上限，避免无限额度）
```

实现要求：

- 每日配额与每分钟限流在 18.1 描述的**同一个 `BEGIN IMMEDIATE` 事务**中检查与递增，不单独开事务；`used_day` / `used_count` 同样在该事务内原子更新，不允许「读取旧值 → 加一 → 写回」。任一超限则整个事务回滚，两个计数都不变。
- 配额键按 Key 维度独立；旧 Key 迁移期间也要单独计数与审计。
- 429 响应必须带 `Retry-After`（到窗口重置的秒数），客户端按该值退避。

### 18.3 客户端退避

- 收到 429 后按 `Retry-After` 等待；没有该头时使用指数退避（带上限与抖动）。
- 禁止 429 后每秒继续请求。
- 退避状态在 Key 修改或配置重载后清除。

---

## 19. 旧 Key 迁移（审查 10）

服务端支持通过环境变量注入旧 Key（例如 `EPG_LEGACY_KEY`，实际 Key 值不得写进文档）：

1. **迁移期旧 Key 只映射为 `read`，绝不映射为 `admin` 或 `refresh`。** 旧 Key 泄露的主要风险是共享只读数据，不能重新引入全局管理权限。
2. 旧 Key 使用 `api_keys` 中独立记录标记（如 `name = 'legacy'`、`key_prefix` 标识），以便统计。
3. 只要旧 Key 被使用，就在日志中记录脱敏警告：

```text
legacy api key used scope=read
```

4. 所有文档示例改为 `YOUR_API_KEY`；设计文档与 API 文档中不得出现真实 Key 明文。
5. 新客户端改用每客户端独立 `read` Key；旧版客户端若确实需要 `POST /api/refresh`，必须先查现有客户端调用情况再决定是否兼容，**不能默认给旧 Key 开通 `refresh`**。
6. 必须设置旧 Key 的明确失效日期（如 `EPG_LEGACY_KEY_EXPIRES_AT`），到期无条件失效。
7. 按 Key、按接口统计旧 Key 使用量：记录调用次数、路径、时间，用于判断下线时机。
8. 7 天只作为最短观察期，不是唯一判据；必须结合客户端实际活跃周期（如完整周活跃、节假日周期）判断。定期（迁移期内至少每周）检查旧 Key 使用报告，再决定是否关闭。

---

## 20. 客户端改造（审查 18）

### 20.1 配置项

`AppSettings` 建议新增：

```text
EpgApiBaseUrl
EpgApiKey
EpgApiEnabled
```

默认值建议：

```text
EpgApiBaseUrl = https://iptvepg.8x86.com
EpgApiKey = 空
EpgApiEnabled = true
```

明确行为：

- **Key 为空时不发送任何 EPG 请求**，在设置界面提示用户配置，不产生 401 噪音。
- 401（Key 无效/吊销）后进入熔断状态，停止后续重复请求，直到用户修改 Key 或显式重试；避免每换台一次就打一次 401。
- Key 修改后清除旧鉴权错误状态；支持 Key 轮换时无需重启客户端（按需读取配置或监听配置变更）。
- Windows 客户端本地保存 Key 时使用 DPAPI（`ProtectedData.Protect`/`CryptProtectData`，`DataProtectionScope.CurrentUser`）保护配置中的 Key，不明文存普通 JSON；DPAPI 不防本机恶意程序，但能降低直接复制配置文件的泄露风险。

**旧明文配置迁移（审查 11）：**

1. 首次启动发现旧版明文 Key 时，先读取明文，调用 `ProtectedData.Protect` 加密；
2. 加密成功后再保存新配置；
3. 确认新配置写入成功后才清除旧明文 Key，中途失败保留原状可重试；
4. DPAPI 解密失败时**不得把密文当作 Key 发送**，按配置错误处理并提示用户重新输入；
5. `CurrentUser` 模式下密文绑定 Windows 用户身份：配置备份/恢复到另一台电脑或另一个用户时必须重新输入 Key，不能假设可直接解密；迁移与恢复过程不得把明文 Key 写入日志。

- 客户端不得内置真实 Key；Key 不随日志、崩溃报告、截图导出；Key 可被随时替换，无需重新编译。

### 20.2 错误提示

EPG API 返回错误时：

| HTTP 状态 | 客户端提示 |
|---|---|
| 401 | EPG Key 无效或已吊销 |
| 403 | EPG Key 没有访问权限 |
| 429 | EPG 请求过多，请按提示稍后重试 |
| 404 | 该频道暂无 EPG 数据 |
| 500 / 网络错误 | EPG 服务暂不可用 |

要求：

- 不因为这些错误影响播放；
- 不弹阻塞式错误框；
- 在状态栏或频道详情中提示即可；
- 429 按 `Retry-After`/指数退避处理，不立即重试。

---

## 21. 文档改造（审查 20）

`docs/API-使用说明.md` 必须修改：

1. 实施前必须先检查 Flask 当前所有 `/api/*` 路由、HTTP Method、认证要求、其他调用入口与调用方，确认响应格式不因鉴权改造而改变。清单见第 26 节。
2. 基本信息表里的 API Key 改为 `YOUR_API_KEY`。
3. 所有 curl 示例改为 `YOUR_API_KEY`。
4. Python 示例改为从环境变量读取：

```python
import os

BASE = "https://iptvepg.8x86.com"
API_KEY = os.environ["EPG_API_KEY"]
HEADERS = {"X-API-Key": API_KEY}
```

5. 增加权限表（`/api/sources` 不在 `read` 中）：

```text
read    → /api/channels /api/epg /api/now
refresh → POST /api/refresh
admin   → 第一版不签发 API Key；仅本地运维/独立入口可访问 /api/sources
Key 管理 → 服务器本地 CLI（依赖 OS 账户权限），无 HTTP 管理接口、无 key_admin scope
```

6. 增加错误码 `403`、`429`，说明 429 带 `Retry-After`。
7. 安全改造不得改变现有接口的 JSON 响应结构；只改鉴权头与说明文字。

---

## 22. API Key 验收标准

实现完成后应满足：

1. 不带 Key 调 `/api/channels` 返回 `401`。
2. 错误 Key 调 `/api/channels` 返回 `401`。
3. `read` Key 可以调 `/api/channels`、`/api/epg`、`/api/now`。
4. `read` Key 调 `/api/refresh` 返回 `403`；调 `/api/sources` 返回 `403`（除非按 13.4 过滤字段后另行开放）。
5. `refresh` Key 只能调 `/api/refresh`。
6. 不存在 `key_admin` scope / `epg_key_admin_` Key；第一版不签发 admin API Key；Key 管理无 HTTP 接口；接口白名单与 13.1 一致，`admin` 不默认拥有全部接口；`OPTIONS /api/*` 预检不要求 Key 但拒绝不受信任 Origin 与未授权 Method/Header，实际请求仍全部鉴权。
7. 被吊销 Key 立即返回 `401`；`enable` 无法恢复已吊销 Key。
8. 过期 Key 返回 `401`。
9. 超过 quota/限流返回 `429` 并带 `Retry-After`。
10. IP 白名单不匹配的 Key 返回 `403`。
11. 日志中找不到完整 Key、Token 或认证头明文。
12. 文档中找不到真实 Key。
13. 旧 Key 迁移期仅有 `read` 权限，调用有警告日志与统计，且有明确失效日期。
14. Key 轮换时不需要同时升级所有客户端。
15. 两个 Flask worker 并发请求时配额不会被突破（原子计数）。
16. 客户端 Key 为空时不发请求；401 后停止重复请求；修改 Key 后恢复；429 后退避。
17. Web 页面只允许 `read` Key，有 CSP 与 CORS 约束，提供清除本地 Key 操作。
18. `/api/sources` 不作为公网 API：默认公网路由返回 404/不转发；本地 CLI 或本地入口可获取状态；部署配置明确写出访问方式。
19. 非可信来源提交的 `X-Forwarded-For` 不影响 IP 白名单判定；只有配置中的可信代理转发头生效。
20. `manage_keys.py create` 不传配额时按 scope 写入默认配额；`quota_per_day` 无 NULL。
21. 分钟计数未超但每日配额已超时，事务回滚，分钟计数保持不增加；429 审计事件单独记录。
22. 服务端部署环境 SQLite 版本满足 ≥ 3.35.0 或已采用不依赖 RETURNING 的等效实现。

---

# 第三部分：落地与验收

## 23. 建议落地顺序

### 阶段一：接口盘点与兼容性准备（不依赖数据库）

1. 检查现有 Flask 全部路由、Method、调用方与 Key 使用位置（清单见 26.1）。
2. 文档去掉真实 Key，curl/Python 示例统一 `YOUR_API_KEY`。
3. 建立接口→scope 白名单（13.1），确认 `/api/sources` 不进 `read`。
4. 明确旧 Key 只读迁移策略、失效日期与下线判据。
5. 确定数据库迁移与回滚方案；确认所有接口 JSON 响应结构不变。
6. 明确 CORS 白名单与 `OPTIONS` 预检处理方式。

> 阶段一不写鉴权中间件：中间件需要读 Key 数据库，必须先有表与记录。

### 阶段二：服务端认证基础设施

1. 创建 `api_keys` / `api_key_events` / `api_key_counters` 表。
2. 建立 Key 生成、HMAC Hash、校验与本地 `manage_keys.py`（只签发 `read` / `refresh`）。
3. 实现 scope 中间件与接口白名单、旧 Key 只读兼容。
4. 实现 SQLite 固定窗口原子限流、分钟与每日配额双检查单事务、超限回滚、429 与 `Retry-After`；确认 SQLite ≥ 3.35.0。
5. 实现日志脱敏、OPTIONS 预检的独立 CORS 校验、可信代理 IP 规则。
6. 按 13.4 确定 `/api/sources` 本地 CLI/本地入口实现，公网默认不开放。
7. 完成接口权限、吊销、并发配额、预检、代理 IP 等服务端测试。

### 阶段三：客户端配置与配额

1. 客户端支持 EPG Base URL / Key 配置，Key 为空不发请求。
2. 401 熔断、429 退避、Key 轮换无需重启。
3. DPAPI 加密与旧明文配置迁移。
4. 为每台桌面客户端签发独立 `read` Key，设置每日配额并纳入日志追踪。

### 阶段四：时移检测

1. 新增 `TimeShiftProbeService`（TotalBudget、SingleFlight、并发信号量、流式 256 KB 读取、截断标记、最终响应 URL 解析相对 URI、SSRF URL 安全策略）。
2. `CheckResult` 增加结构化时移字段（含声明/验证窗口、历史播放列表/Segment 验证标志、绝对时间依据）。
3. `ChannelChecker` 在线后调用探测，失败不影响原状态。
4. 频道详情显示时移证据等级与 UI 文案，不给未验证能力显示 `Yes`。
5. 增加单元测试与验收矩阵。

### 阶段五：增强（不作为本轮验收条件）

1. HMAC 请求签名 + 时间戳 + nonce 防重放（现有 HTTPS + 独立可吊销 Key + 限流 + 配额已覆盖主要实际风险，且签名不能解决客户端 Key 被逆向提取）。
2. 可选：历史 Segment 可访问验证、HTTP 管理接口（需单独鉴权与审计并重新评审权限模型）。
3. 时移频道过滤。
4. EPG 节目表与时移证据结合展示。

---

## 24. 建议修改文件清单

### 客户端（`d:/iptv` 仓库）

- `src/IptvDesktop/Models/CheckResult.cs`
- `src/IptvDesktop/Models/AppSettings.cs`
- `src/IptvDesktop/Services/AppSettingsStore.cs`
- `src/IptvDesktop/Services/TimeShiftProbeService.cs`（新增）
- `src/IptvDesktop/Services/TimeShiftCache.cs`（新增）
- `src/IptvDesktop/Services/ChannelChecker.cs`
- `src/IptvDesktop/Controllers/CheckController.cs`
- `src/IptvDesktop/MainForm.cs`
- `src/IptvDesktop/UI/ChannelDetailsDialog.cs`
- `tests/IptvDesktop.Tests/ChannelCheckerTests.cs`
- `tests/IptvDesktop.Tests/TimeShiftProbeServiceTests.cs`（新增）

### 文档

- `docs/API-使用说明.md`
- `docs/时移检测与API-Key安全改造-开发文档.md`（本文）

### EPG Flask 服务端（独立项目，不在 `d:/iptv` 中）

实现方应在其独立服务目录内修改：

- 鉴权中间件（scope、旧 Key 只读迁移、日志脱敏）；
- SQLite 表初始化与原子计数；
- Key 管理 CLI；
- `/api/refresh` scope、`/api/sources` 权限/字段过滤；
- 429 与 `Retry-After`；
- 文档示例。

---

## 25. 项目边界与验收分工（审查 19）

本文包含两个独立项目，交接时必须分开验收，不能只改桌面客户端就声称 API Key 改造完成。

| 功能 | 所属项目 |
|---|---|
| 时移探测 | .NET 桌面客户端（`d:/iptv`） |
| 时移缓存 | .NET 桌面客户端 |
| 时移 UI | .NET 桌面客户端 |
| API Key 鉴权 | Flask 服务端（独立仓库） |
| API Key 数据库 | Flask 服务端 |
| Key 管理 CLI | Flask 服务端 |
| API 限流 | Flask 服务端 |
| 客户端 Key 配置、DPAPI 保护 | .NET 桌面客户端 |

验收要求：

- 客户端验收：时移判定/缓存/并发/UI；EPG Key 配置行为（空 Key、401 熔断、退避、DPAPI）。
- 服务端验收：scope 中间件、吊销/过期、限流原子性、日志脱敏、旧 Key 迁移、文档示例。
- 两端联调只验证契约：请求头、状态码、`Retry-After`、JSON 响应结构不变。

---

## 26. 实施前 API 兼容性检查与扩展验收矩阵（审查 20、六）

### 26.1 实施前必须完成的检查清单

1. 列出 Flask 当前所有 `/api/*` 路由（已核对本文档：`/api/channels`、`/api/epg`、`/api/now`、`/api/sources`、`/api/refresh`）。
2. 确认每个接口的 HTTP Method（`/api/refresh` 为 POST，其余为 GET）。
3. 确认哪些接口需要认证（全部 `/api/*` 实际请求；`OPTIONS` 预检除外，按 17.0 独立处理）。
4. 确认 `/api/refresh` 是否存在其他调用入口（定时任务、网页、脚本）。
5. 确认是否存在网页之外的其他客户端（桌面客户端、第三方脚本）。
6. **确认现有 JSON 响应格式不因鉴权改造而改变**；只改请求头与错误码。
7. 确认所有 API Key 使用位置（客户端配置、网页、文档、定时任务）。
8. 注意：`docs/API-使用说明.md` 中的 `/api/sources` 响应示例包含上游 URL 与内部错误字段，已确认不适合直接开放给 `read`。

Flask 服务端代码未在本仓库中，以上第 1～7 项的实际执行需在服务端项目完成；本仓库能完成的是文档与客户端部分。

### 26.2 扩展验收矩阵

| 测试场景 | 预期结果 |
|---|---|
| 100 个频道共用一个 URL | 只发起一次实际探测 |
| 100 个不同 URL 同时检测 | 并发不超过 `TimeShiftProbeMaxConcurrency = 4` |
| HTTP 忽略 `Range` | 实际读取仍不超过 256 KB |
| 压缩响应 | 解压后读取仍不超过 256 KB |
| Master Playlist 有多个 Variant | 只选一个普通视频 Variant，不遍历全部 |
| Master Variant 失效 | 有限重试；不影响原频道在线状态 |
| 服务器重定向 | 不超过 5 次、不降级 HTTPS→HTTP、跨域不泄露 `Authorization` |
| 4 秒内没有完成探测 | 整个探测自动结束，返回 `Unknown` |
| 缓存 JSON 损坏 | 自动恢复，不影响测活 |
| 强制检测 | 不重复并发请求 |
| 普通直播 EVENT | 不直接判定 `Yes` |
| 普通直播有 30 分钟窗口 | 判 `Unknown`，不判 `Yes` |
| HLS URL 有 DVR 字样 / `starttime` 参数 | 判 `Possible`，不判 `Yes`/`Limited` |
| HLS 参数有文档但未验证 | 判 `Possible` |
| HLS 历史播放列表 GET 验证成功（有 `PROGRAM-DATE-TIME` 或明确映射） | 判 `Limited`，`VerifiedWindowSeconds` 有值 |
| 历史响应只有 `#EXTINF`/分片顺序 | 判 `Possible`，`HistoricalPlaylistConfirmed = false` |
| 响应在 256 KB 处被截断 | `ManifestReadTruncated = true`，不确认完整窗口/历史验证 |
| 本轮未做历史 Segment 验证 | `HistoricalSegmentVerified` 恒 `false`，不出现 `Yes` |
| 历史请求返回 403/404 但无法确认参数/时间/鉴权正确 | 判 `Possible`/`Unknown`，不判 `No` |
| URL 中普通单词含 `dvr` 子串 | 不作为 DVR 证据 |
| 已结束直播有 `ENDLIST` 无类型 | 不判定 `Vod`，判 `Unknown` |
| DASH `dynamic` 无 depth | 判 `Unknown`，不判 `No` |
| DASH `dynamic` + depth | 判 `Possible`；受支持寻址形式覆盖才判 `Limited`，且 `VerifiedWindowSeconds = null`，不判 `Yes` |
| DASH 使用 `SegmentBase` 等未支持寻址 | 退回 `Possible`/`Unknown`，不判 `No` |
| DASH `timeShiftBufferDepth="PT0S"` | 判 `No` |
| DASH static | UI 显示“静态播放列表”，不显示“完整归档”；`Vod` 需按 `Protocol`/`Features` 区分来源 |
| 探测 URL 指向 loopback / link-local / 元数据地址 | 拒绝请求，不改变频道在线状态 |
| 重定向到内网地址 | 每跳重新校验并拒绝；私有网段默认禁止、显式配置后才允许 |
| DNS 解析结果与连接 IP 不一致 | 拒绝连接，防止 DNS rebinding |
| Master 经 CDN 重定向后含相对 Variant URI | 以最终响应 URL 为基准解析，请求地址正确 |
| 两个 Flask worker 同时请求 | 固定窗口配额不会被并发突破 |
| 超限请求 | 事务回滚，分钟与每日计数均不递增，仅记录 429 审计事件 |
| 分钟未超但每日配额已超 | 事务回滚后分钟计数保持不增加 |
| 非可信 `X-Forwarded-For` | 不影响 IP 白名单判定；仅可信代理转发头生效 |
| 公网访问 `/api/sources` | 默认 404/不转发；本地 CLI/本地入口可获取状态 |
| `create` 不传 `--quota-per-day` | 按 scope 写入默认 10000/100，`quota_per_day` 无 NULL |
| SQLite 版本低于 3.35.0 | 拒绝启动或采用不依赖 RETURNING 的等效实现 |
| `OPTIONS /api/*` 预检 | 不要求 Key；不受信任 Origin/Method/Header 被拒绝；不进入业务逻辑 |
| 实际 GET/POST 请求 | 全部经过 Key 鉴权 |
| 不存在的 scope | 无 `key_admin`，无 `epg_key_admin_` Key；第一版不签发 admin Key |
| Key 被吊销 | 后续请求立即失效 |
| 旧 Key 迁移期 | 只能调用 `read` 接口，不能刷新/管理 |
| Key 为空 | 客户端不发送 EPG 请求 |
| DPAPI 解密失败 | 不把密文当 Key 发送，提示重新输入 |
| 429 返回 | 客户端按 `Retry-After` 退避，不立即重试 |
| 401 返回 | 客户端停止重复请求，修改 Key 后恢复 |

### 26.3 审查结论与优先级

| 项目 | 结论 |
|---|---|
| 时移检测设计 | v0.4 已补绝对时间依据、截断标记、SSRF 防护；`Yes` 只能来自历史媒体验证 |
| 缓存与并发设计 | 已补 SingleFlight、原子替换、分级 TTL、双计数单事务与回滚 |
| API Key 架构 | 独立 read/refresh Key、Hash、本地 CLI；默认配额明确，SQLite 版本要求明确 |
| 权限与迁移设计 | 无 `key_admin`、旧 Key 只读、admin 不签发、`/api/sources` 有明确本地运维机制 |
| 客户端配置与安全 | 空 Key、熔断、退避、DPAPI 迁移、可信代理 IP 规则 |
| 工程验收标准 | 第 11、22、26 节已覆盖三轮审查的全部验收场景 |

落地优先级：

1. 时移判定逻辑（绝对时间依据、截断处理，宁可 `Unknown` 也不要误报 `Yes`）。
2. 时移探测安全：SSRF URL/重定向检查、DNS 解析后实际 IP 校验。
3. 服务端认证基础设施：建表 → Key 生成/校验 → 中间件 → 双计数单事务限流（严格按阶段一、二顺序）。
4. 权限与运维入口：删除 `key_admin`、接口白名单、旧 Key 只读、`/api/sources` 本地化。
5. 客户端配置、DPAPI 迁移、UI 与测试。

**给开发 AI 的硬约束：不要自行发挥 HLS/DASH 判定规则。** 普通动态 HLS 的分片窗口、EVENT、ENDLIST、DVR 参数名、DASH 的 `timeShiftBufferDepth` 与 MPD 中的 Segment 描述都只是未验证证据，必须按第 8.3、9.3 节判定表与第 8.5 节边界映射。本轮不下载视频分片，因此第一版不应出现 `Yes`；否则会出现「单元测试全绿、列表显示大量可时移、实际几乎不能回退」的结果。
