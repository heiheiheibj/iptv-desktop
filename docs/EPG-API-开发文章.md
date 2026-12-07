# EPG API 服务开发文章

> 本文是**规格说明与实现交接文档**，供实现方直接照此开发。本文不包含实现代码；仓库里目前也不要预先创建 `epg-api/` 代码目录，避免与实现方冲突。
>
> 目标：做一个独立的 Python + Flask 服务，定时轮询下载 XMLTV 节目表，**默认遍历当前 M3U 清单里的全部频道并尽力匹配**；其中「中国大陆、港澳台、美国、日本、韩国」作为优先保障地区。通过带 API Key 的 HTTP API 提供查询，并附一个简单网页。

---

## 1. 背景：M3U 不是节目表

当前 IPTV 项目的 `data/index.m3u` 提供的是**直播流地址清单**，每行 `#EXTINF` 带 `tvg-id`、`tvg-logo`、`group-title` 等元数据；它本身不包含“现在播什么、接下来播什么”。

节目预报来自另一套数据：**XMLTV**。XMLTV 是 XML 文件，通常 gzip 压缩，结构如下：

```xml
<tv>
  <channel id="ABCNewsLive.us@SD">
    <display-name>ABC News Live</display-name>
  </channel>
  <programme start="20261206230000 +0000" stop="20261207000000 +0000" channel="ABCNewsLive.us@SD">
    <title lang="en">ABC News Live</title>
    <desc>...</desc>
    <category>News</category>
  </programme>
</tv>
```

播放器/服务把 M3U 的 `tvg-id` 与 XMLTV 的 `<channel id>` 对应起来，才能显示节目表。本服务要解决的核心问题是：**不同 EPG 源的频道 ID 规则不一致，不能只靠精确 ID 匹配**。

---

## 2. 总体架构

```text
data/index.m3u
      |
      | 解析出全部频道并标记重点地区（CN/HK/MO/TW/US/JP/KR）
      v
配置 sources.json  ---->  Poller 后台线程
                             |  HTTP GET + ETag/Last-Modified
                             |  gzip 解压
                             |  XMLTV iterparse
                             |  频道匹配 / 地区过滤
                             v
                        SQLite (epg.sqlite3)
                             |
                             v
        Flask API (X-API-Key)  ---->  /api/channels
                                      /api/epg
                                      /api/now
                                      /api/sources
                                      POST /api/refresh
                                      /
                                      v
                                 浏览器网页
```

关键设计原则：

1. **服务器直连互联网，不需要代理**。代理仅作为本机开发调试时的可选项 (`PROXY_URL`)，默认空。
2. **每个 EPG 源独立配置刷新周期**，大源低频，小源高频。
3. **轮询器写 SQLite，API 只读 SQLite**，避免每次请求解析几十 MB XML。
4. **匹配用精确 ID + ID 去画质后缀 + 显示名归一化**三级兜底。
5. **频道范围默认全量**：当前 M3U 约 11435 个不同 `tvg-id` 全部进入匹配流程，不硬编码只留 7 个地区；7 个重点地区只作为优先级和验收基线。
6. **源失败互不影响**：某个源下载/解析失败只更新自己的状态，其他源照常工作。

---

## 3. 要拉的 EPG 源清单

下面是实测过的源。实现方应把它们写进 `sources.json`，并支持后续直接加条目而不用改代码。

| id | 名称 | URL | 地区 | 实测大小 | 频道/节目 | 说明 |
|---|---|---|---|---:|---:|---|
| `epg_pw_cn` | epg.pw 中国大陆 | `https://epg.pw/xmltv/epg_CN.xml.gz` | CN | 447 KB | 701 / 35999 | 频道 ID 是数字，必须靠显示名匹配 |
| `epg_pw_hk` | epg.pw 香港 | `https://epg.pw/xmltv/epg_HK.xml.gz` | HK | 1.76 MB | 237 / 48218 | 数字 ID，显示名匹配 |
| `epg_pw_tw` | epg.pw 台湾 | `https://epg.pw/xmltv/epg_TW.xml.gz` | TW | 2.19 MB | - | 数字 ID，显示名匹配 |
| `epg_pw_jp` | epg.pw 日本 | `https://epg.pw/xmltv/epg_JP.xml.gz` | JP | 2.23 MB | - | 数字 ID；另有小源可备用 |
| `iptv_epg_jp` | iptv-epg 日本备用 | `https://iptv-epg.org/files/epg-jp.xml.gz` | JP | 91 KB | - | 小源，作为 JP 补充 |
| `iptv_epg_kr` | iptv-epg 韩国 | `https://iptv-epg.org/files/epg-kr.xml.gz` | KR | 123 KB | 251 / 18072 | ID 形如 `ArirangTV.kr`，去掉 `@SD/@HD` 后可匹配 |
| `epg_lat_kr` | epg.lat 韩国备用 | `https://epg.lat/files/kr.xml.gz` | KR | 500 KB | 261 / 21068 | 默认禁用，主源失败时启用 |
| `epg_pw_us` | epg.pw 美国 | `https://epg.pw/xmltv/epg_US.xml.gz` | US | 29 MB | - | 很大，刷新周期设 360 分钟 |
| `kanya_us` | kanya 美国轻量源 | `https://epg.kanya.io/us/guide.xml.gz` | US | 4.8 MB | 1401 / 63838 | 刷新周期 60 分钟 |
| `broadcastatlas` | broadcastatlas 全球兜底 | `https://broadcastatlas.com/guide.xml.gz` | 全部 | 0.72 MB | 581 / 18178 | 包含目标地区频道，如 `ABCNewsLive.us@SD`；服务器直连 |
| `iptv_epg_{cc}` | iptv-epg.org 按国家源 | `https://iptv-epg.org/files/epg-{cc}.xml.gz` | 64 国 | 单源通常 0.1~2 MB | - | 按国家模板生成条目，`cc` 为小写 ISO 国家码 |
| `epg_lat_{cc}` | epg.lat 按国家源 | `https://epg.lat/files/{cc}.xml.gz` | 59 国 | 单源通常 0.2~2 MB | - | 按国家模板生成条目，作为 iptv-epg.org 的补充/备用 |
| `epg_pw_{CC}` | epg.pw 按国家源 | `https://epg.pw/xmltv/epg_{CC}.xml.gz` | 多国 | 差异大 | - | 按国家模板生成条目，`CC` 为大写 ISO 国家码；频道 ID 多为数字，依赖显示名匹配 |

**`iptv-epg.org` 实测可用国家码（64）**：`al, am, au, at, bs, by, be, bo, ba, br, bg, ca, cr, hr, cz, dk, do, sv, fi, fr, ge, de, gr, gt, hn, hk, hu, is, in, id, il, it, jm, lv, lt, lu, mk, my, mt, mx, me, nl, nz, ni, no, pa, py, pl, pt, ro, ru, rs, sg, za, es, se, ch, tw, th, tt, tr, gb, us, ve`

**`epg.lat` 实测可用国家码（59）**：`al, ar, au, at, be, ba, br, bg, ca, cl, co, cr, hr, cy, cz, dk, do, ec, fi, fr, de, gr, hu, in, id, ie, il, it, jp, lv, lt, lu, my, mt, mx, nl, nz, no, pa, pe, pl, pt, ro, rs, sg, sk, za, kr, es, se, ch, th, tr, ua, ae, uk, us, uy, vn`

实现方应在 `sources.json` 中按模板批量生成这些按国家源条目，而不是手写 123 条；配置里保留每个条目的 `enabled`、`regions`、`interval_minutes`，方便关停失效源。

不使用的源：

- `https://epg.pw/xmltv/epg_KR.xml.gz`：实测只有 180 字节，基本空。
- `https://epg.pw/xmltv/epg_MO.xml.gz`：404。

`sources.json` 条目结构示例（文档示例，不落盘为代码）：

```json
{
  "id": "epg_pw_cn",
  "name": "epg.pw 中国大陆",
  "url": "https://epg.pw/xmltv/epg_CN.xml.gz",
  "regions": ["CN"],
  "interval_minutes": 30,
  "enabled": true
}
```

字段含义：

- `id`：稳定唯一标识，用作数据库 `source_id`。
- `regions`：该源允许参与匹配的地区。
- `interval_minutes`：该源刷新周期。
- `enabled`：是否启用。

---

## 4. 配置规范

`config.example.json` 应包含以下字段；运行时用同名 `config.json` 覆盖，并支持环境变量覆盖。

```json
{
  "api_key": "change-me-please",
  "host": "127.0.0.1",
  "port": 8899,
  "proxy_url": "",
  "m3u_path": "../data/index.m3u",
  "db_path": "data/epg.sqlite3",
  "sources_file": "sources.json",
  "include_all_channels": true,
  "priority_regions": ["CN", "HK", "MO", "TW", "US", "JP", "KR"],
  "tz_offset_hours": 8,
  "request_timeout_seconds": 120,
  "default_poll_interval_minutes": 30
}
```

环境变量优先级最高：

| 环境变量 | 覆盖字段 | 说明 |
|---|---|---|
| `EPG_API_KEY` | `api_key` | 生产环境必须设置，不要用默认值 |
| `EPG_HOST` | `host` | 公网部署设 `0.0.0.0` |
| `EPG_PORT` | `port` | 默认 8899 |
| `PROXY_URL` | `proxy_url` | 仅本机测试用，如 `http://127.0.0.1:7890` |
| `EPG_DB_PATH` | `db_path` | SQLite 路径 |
| `EPG_M3U_PATH` | `m3u_path` | M3U 路径 |

---

## 5. M3U 解析与地区过滤

实现方按以下规则从 M3U 生成目标频道清单。

### 5.1 解析 `#EXTINF`

用正则提取属性：

```text
tvg-id="..." tvg-logo="..." group-title="..." name
```

保留字段：`tvg_id`、`name`、`group_title`、`url`。

### 5.2 地区判定

优先按 `tvg_id` 域名后缀判定，**任意两位国家码都接受**，不再只认 7 个重点地区：

| 后缀形式 | 地区 |
|---|---|
| `.cn@` | CN |
| `.hk@` | HK |
| `.tw@` / `.mo@` | TW / MO |
| `.us@` | US |
| `.jp@` | JP |
| `.kr@` | KR |
| `.xx@`（其它合法两位码） | 对应国家码 XX |

重点地区 `CN/HK/MO/TW/US/JP/KR` 在 API 排序和网页默认筛选中优先展示；其它国家码频道同样进入匹配流程，只是没有默认置顶。

如果 `tvg_id` 没有两位国家码后缀，再用 `group_title` 或频道名关键词兜底，例如 `CCTV`、`凤凰`、`中天`、`NHK`、`KBS`、`SBS`、`CNN`、`FOX` 等。仍然无法判定地区的频道，仍可参与全球兜底源（broadcastatlas / kanya）的精确 ID 与名称匹配，命中则保留。

> 注意：当前 `data/index.m3u` 里存在 `AlJazeera.qa@English` 等 `.qa@` 频道。由于现在默认全频道匹配，它们也会被处理；但它们不是重点地区，所以不作为文档示例。示例统一使用 `ABCNewsLive.us@SD`、`YTN.kr@SD`、`CCTV9.cn@SD`。

### 5.3 频道归一化

```python
def normalize_name(s):
    s = s.casefold()
    s = re.sub(r"\b(?:hd|sd|fhd|uhd|4k|720p|1080p)\b", " ", s)
    s = re.sub(r"\[[^\]]*\]", " ", s)   # 去掉 [406] 之类编号
    return "".join(ch for ch in s if ch.isalnum())

def id_base(s):
    return re.sub(r"@.*$", "", s).casefold()
```

---

## 6. 频道匹配规则

每个 EPG 源解析出 `<channel id>` 和所有 `<display-name>`；M3U 每个频道也生成别名集合。按以下顺序匹配：

1. `tvg_id` 精确等于 XMLTV `<channel id>`；
2. `id_base(tvg_id)` 等于 `id_base(xmltv_id)`；
3. `normalize_name(m3u_name)` 等于任一 `normalize_name(display-name)`。

匹配成功后，把该 XMLTV 频道的所有 `<programme>` 归属到对应 M3U 频道，数据库里存 `m3u_key = tvg_id`。

示例：

- `ABCNewsLive.us@SD` 精确命中 broadcastatlas 的 `ABCNewsLive.us@SD`（已实测）。
- `YTN.kr@SD` 去后缀成 `ytn.kr`，命中 iptv-epg 韩国源的 `ytn.kr`（已实测）。
- epg.pw 的数字 ID（如 `539631`）无法与 `CCTV9.cn@SD` 匹配，但 `<display-name>CCTV-9 纪录</display-name>` 归一化后可命中频道名（已实测）。

同一 M3U 频道可能被多个源命中；`programs` 表允许同源重复节目去重，但不同源可以共存。查询时按 `start_utc` 排序并优先返回较新 `fetched_at` 源的数据，或按 `source_id` 去重后合并，具体见第 9 节。

---

## 7. XMLTV 下载与解析

### 7.1 下载

- 使用 `requests.get(url, headers=..., timeout=(10, timeout_seconds))`。
- `headers` 带 `User-Agent: EPG-API/1.0`。
- 如果数据库里该源有 `etag` 或 `last_modified`，请求时带 `If-None-Match` / `If-Modified-Since`；返回 304 时只更新 `last_fetch`，跳过解析。
- `proxy_url` 非空时传给 `proxies={"http": proxy_url, "https": proxy_url}`；为空时不传。
- 通过响应头 `Content-Encoding: gzip` 或 URL 后缀 `.gz` 判断 gzip，用 `gzip.decompress` 解压。

### 7.2 解析

建议用 `xml.etree.ElementTree.iterparse`，避免 29 MB 的 US 文件一次性占内存。

处理顺序：

1. 遇到 `<channel>`：读 `id` 和所有 `<display-name>`，构建 `xmltv_id -> aliases`。
2. 用第 6 节规则与 M3U 频道匹配，得到 `matched_ids: set(xmltv_id)`。
3. 遇到 `<programme>`：若 `channel` 属性不在 `matched_ids`，跳过；否则解析：
   - `start` / `stop`：XMLTV 格式 `yyyyMMddHHmmss ±HHMM`，转 UTC ISO 字符串存储；
   - `title` / `desc` / `category`：取文本并 strip。
4. 每个元素处理后 `elem.clear()`。

### 7.3 入库

每个源一次事务：

```sql
DELETE FROM channels WHERE source_id = ?;
DELETE FROM programs WHERE source_id = ?;
-- 插入新 channels / programs
UPDATE sources SET ... WHERE id = ?;
```

解析失败时回滚，只更新 `sources.status='error'` 和错误信息。

---

## 8. SQLite 数据模型

数据库路径默认 `data/epg.sqlite3`，首次启动自动建表。

```sql
CREATE TABLE IF NOT EXISTS sources (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    url TEXT NOT NULL,
    regions TEXT NOT NULL,
    interval_minutes INTEGER NOT NULL,
    enabled INTEGER NOT NULL,
    etag TEXT,
    last_modified TEXT,
    last_fetch TEXT,
    status TEXT NOT NULL DEFAULT 'never',
    error TEXT,
    channel_count INTEGER NOT NULL DEFAULT 0,
    program_count INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS channels (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    source_id TEXT NOT NULL,
    xmltv_id TEXT NOT NULL,
    m3u_key TEXT NOT NULL,
    name TEXT NOT NULL,
    region TEXT NOT NULL,
    aliases TEXT NOT NULL,
    UNIQUE(source_id, xmltv_id)
);

CREATE TABLE IF NOT EXISTS programs (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    source_id TEXT NOT NULL,
    m3u_key TEXT NOT NULL,
    region TEXT NOT NULL,
    start_utc TEXT NOT NULL,
    end_utc TEXT NOT NULL,
    title TEXT NOT NULL,
    description TEXT,
    category TEXT
);

CREATE INDEX IF NOT EXISTS idx_programs_channel_start
    ON programs(m3u_key, start_utc);
CREATE INDEX IF NOT EXISTS idx_programs_region_start
    ON programs(region, start_utc);
CREATE INDEX IF NOT EXISTS idx_channels_m3u
    ON channels(m3u_key);
```

所有时间以 UTC ISO-8601 字符串存储，例如 `2026-12-06T15:00:00+00:00`；API 展示时按 `tz_offset_hours` 转本地时间。

---

## 9. 轮询策略

1. 服务启动时先同步拉一次所有启用的源（可按源并发，建议最多 4 并发）。
2. 之后后台线程每 60 秒检查一次，哪些源距上次拉取超过 `interval_minutes` 就拉。
3. `POST /api/refresh` 触发一次全量刷新；若已有刷新任务在进行，返回 `409`，不要并发重复拉同一个源。
4. 大源（US 29 MB）默认 360 分钟；小源 30~60 分钟。
5. 源失败时保留上次数据库内容，不清空节目，只更新 `sources.status/error`。

---

## 10. API 设计

### 10.1 鉴权

- 所有 `/api/*` 请求必须带请求头：`X-API-Key: <api_key>`。
- 服务端用 `hmac.compare_digest` 常量时间比较。
- 缺失或错误返回 `401 {"error": "unauthorized"}`。
- `/` 网页本身不鉴权，但页面里输入 Key 并保存到 `localStorage`，所有 API 请求带上。

### 10.2 接口清单

#### `GET /api/channels`

参数：

- `region`：可选，任意两位国家码（重点地区 CN/HK/MO/TW/US/JP/KR 默认优先），多个用逗号分隔；不传则返回全部。
- `q`：可选，频道名或 `tvg-id` 模糊搜索。
- `limit`：默认 200，最大 1000。

响应：

```json
{
  "total": 2,
  "items": [
    {
      "m3u_key": "ABCNewsLive.us@SD",
      "name": "ABC News Live",
      "region": "US",
      "source_count": 1
    }
  ]
}
```

#### `GET /api/epg`

参数：

- `channel`：必填，M3U `tvg-id`。
- `date`：可选，`YYYY-MM-DD`，默认当天（按 `tz_offset_hours`）。
- `source_id`：可选，只看某个源。

响应：

```json
{
  "channel": "ABCNewsLive.us@SD",
  "date": "2026-12-06",
  "items": [
    {
      "start": "2026-12-06T23:00:00+08:00",
      "end": "2026-12-07T00:00:00+08:00",
      "title": "ABC News Live",
      "description": "...",
      "category": "News",
      "source_id": "broadcastatlas"
    }
  ]
}
```

排序按 `start` 升序；同一时间段多个源时，优先 `fetched_at` 较新的源，并在响应里保留 `source_id`。

#### `GET /api/now`

参数：

- `region`：可选；不给则返回全部地区。
- `limit`：默认 200。

响应：每个频道给 `current` 和 `next`，字段同 `/api/epg`。

#### `GET /api/sources`

返回每个源的 `id/name/url/regions/status/last_fetch/channel_count/program_count/error`。

#### `POST /api/refresh`

触发后台刷新。立即返回：

```json
{"status": "accepted"}
```

若已有刷新任务运行：`409 {"error": "refresh already running"}`。

### 10.3 错误格式

统一：

```json
{"error": "message"}
```

HTTP 状态：400 参数错误，401 未授权，404 无此频道，409 刷新冲突，500 服务异常。

---

## 11. 网页设计规格

网页是“数据密集型仪表盘”，不是营销页。按 UI/UX 技能生成的设计系统执行：

### 11.1 设计令牌

| Token | 值 |
|---|---|
| `--color-primary` | `#1E40AF` |
| `--color-on-primary` | `#FFFFFF` |
| `--color-secondary` | `#3B82F6` |
| `--color-accent` | `#D97706` |
| `--color-background` | `#F8FAFC` |
| `--color-foreground` | `#1E3A8A` |
| `--color-muted` | `#E9EEF6` |
| `--color-border` | `#DBEAFE` |
| `--color-destructive` | `#DC2626` |
| `--color-ring` | `#1E40AF` |

字体：Fira Sans / Fira Code，系统缺字体时回退到 `Segoe UI`、`Consolas`。不使用 emoji 作为图标；必要时用内联 SVG 或纯文字标签。

### 11.2 页面结构

1. 顶部：标题、API Key 输入框、地区选择（重点地区 + “全部”）、刷新按钮、数据源状态灯。
2. 左侧：频道列表（按地区分组，重点地区在前，其余按国家码排序，支持搜索）。
3. 右侧：选中频道的节目表，按时间排序，当前节目高亮（用左侧色条 + 文字标签“当前”，不能只靠颜色）。
4. 响应式：375px 时频道列表与节目表上下堆叠；表格行变成卡片，不用横向滚动；≥1024px 时左右分栏。

### 11.3 可访问性

- 所有输入有可见 `<label for>`。
- 焦点环清晰（`outline: 2px solid var(--color-ring)`）。
- 可点击元素 `cursor: pointer`，按钮最小 44×44px。
- 加载超过 300ms 显示骨架/进度文字。
- 错误显示在相关控件附近，并提供重试。
- 尊重 `prefers-reduced-motion`。
- 当前节目用“色条 + 当前文字标签”双重标识。

---

## 12. 部署与运维

### 12.1 本地开发

```powershell
cd d:/iptv/epg-api
python -m venv .venv
.\.venv\Scripts\Activate.ps1
pip install -r requirements.txt
copy config.example.json config.json
# 编辑 config.json，设置 api_key
python app.py
```

浏览器打开 `http://127.0.0.1:8899`。

本机若需要代理测试：

```powershell
$env:PROXY_URL='http://127.0.0.1:7890'
python app.py
```

服务器部署时不要设置 `PROXY_URL`。

### 12.2 生产

- `EPG_API_KEY` 用强随机字符串，绝不提交到 Git。
- `EPG_HOST=0.0.0.0` 时前面应放 Nginx/反向代理并配 HTTPS。
- 生产 WSGI 容器可用 `gunicorn` 或 `waitress`：

```bash
gunicorn -w 2 -b 0.0.0.0:8899 app:app
```

轮询线程只应启动一个进程；多 worker 时用外部定时任务调用 `/api/refresh`，或把 poller 拆成独立进程。

### 12.3 Git 忽略

`.gitignore` 应加入：

```gitignore
epg-api/config.json
epg-api/data/
epg-api/__pycache__/
epg-api/*.pyc
```

---

## 13. 验收标准

实现方完成后，应满足：

1. 服务器无代理环境下能启动并拉到按国家模板生成的源，以及 CN/HK/TW/JP/KR/US 重点源；`channels` 表覆盖当前 M3U 中**全部可匹配频道**，不再硬过滤到 7 个地区。
2. SQLite 中 `sources/programs/channels` 有数据；单个源失败不影响其他源。
3. 不带或带错 `X-API-Key` 访问 `/api/channels` 返回 401。
4. `/api/channels?region=US&q=ABC News Live` 能返回 `ABCNewsLive.us@SD`。
5. `/api/epg?channel=ABCNewsLive.us@SD&date=2026-12-06` 能返回与本文开头示例一致的节目。
6. `/api/now?region=KR` 能返回韩国频道的当前/下一节目。
7. `POST /api/refresh` 返回 202/accepted，重复调用返回 409。
8. 网页在 375px、768px、1024px、1440px 下无明显横向滚动；焦点环、标签、按钮尺寸符合第 11 节。
9. 重新拉取同一个源且 ETag/Last-Modified 未变时，不重复解析大 XML。
10. 所有时间展示按 `tz_offset_hours=8`（可配置）转换，不出现 UTC 与本地时间混用。
11. 非重点地区频道（如 `.qa@`、`.gb@`、`.ca@`）也进入匹配流程；未命中任何源时记录为未匹配，而不是在解析阶段直接丢弃。

---

## 14. 后续扩展

- 增加用户收藏频道表，网页按收藏过滤。
- 增加 `/api/search?q=`，跨频道标题/简介全文搜索。
- 给每个源加 `priority` 字段，同频道多源时按优先级覆盖而不是简单取最新。
- 给 XMLTV 解析加 `category` 归一化，网页按新闻/体育/电影分类过滤。
- 增加 Prometheus 指标：每源最后成功时间、节目数、解析耗时、失败次数。
