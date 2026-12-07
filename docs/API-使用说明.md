# EPG API 使用说明

本文档供客户端 AI 调用本 EPG 服务时参考。服务基于 Flask，通过 IIS 反向代理对外提供 HTTPS 访问。

---

## 一、基本信息

| 项目 | 值 |
| --- | --- |
| 服务名称 | EPG 节目表服务 |
| 对外地址（Base URL） | `https://iptvepg.8x86.com` |
| 本机地址（仅服务器本地） | `http://127.0.0.1:8899` |
| API Key | `YOUR_API_KEY` |
| 鉴权方式 | HTTP 请求头 `X-API-Key` |
| 数据时间格式 | ISO 8601，本地时区 `+08:00` |
| 响应格式 | JSON（UTF-8） |

> 所有 `/api/` 开头的接口都必须带 `X-API-Key` 请求头，否则返回 `401 {"error":"unauthorized"}`。
> 不同 scope 的 Key 只能访问对应接口（见「三、通用约定」）；`/api/sources` 当前仅本地运维/独立运维入口可访问，不对普通只读 Key 开放。
> 权限校验由独立 EPG Flask 服务端实施；本页只描述契约，具体部署需以服务端实际版本为准。

---

## 二、接口清单

### 1. GET /api/channels — 频道列表

返回所有已匹配到 EPG 数据的频道。

| 参数 | 类型 | 必填 | 说明 |
| --- | --- | --- | --- |
| `region` | string | 否 | 地区筛选，如 `CN`、`US`、`KR`；多个用逗号分隔，如 `CN,HK,TW` |
| `q` | string | 否 | 按频道名称或 tvg-id 模糊搜索（不区分大小写） |
| `limit` | int | 否 | 返回条数，1–1000，默认 200 |

**响应示例**
```json
{
  "total": 2674,
  "items": [
    {
      "m3u_key": "ABCNewsLive.us@SD",
      "name": "ABC News Live",
      "region": "US",
      "source_count": 2
    }
  ]
}
```

**调用示例**
```bash
curl -H "X-API-Key: YOUR_API_KEY" \
  "https://iptvepg.8x86.com/api/channels?region=US&q=ABC%20News%20Live&limit=5"
```

---

### 2. GET /api/epg — 指定频道的节目表

返回某个频道某一天的全部节目。同一节目若源提供了多条仅相差几秒的重复记录，已按分钟精度去重。

| 参数 | 类型 | 必填 | 说明 |
| --- | --- | --- | --- |
| `channel` | string | 是 | 频道 ID，即 `/api/channels` 返回的 `m3u_key`，如 `ABCNewsLive.us@SD` |
| `date` | string | 否 | 日期 `YYYY-MM-DD`，默认今天（服务器本地时区） |
| `source_id` | string | 否 | 只看指定数据源，如 `epg_pw_cn`、`broadcastatlas` |

**响应示例**
```json
{
  "channel": "ABCNewsLive.us@SD",
  "date": "2026-12-06",
  "items": [
    {
      "start": "2026-12-06T08:00:00+08:00",
      "end": "2026-12-06T09:00:00+08:00",
      "title": "ABC News Live",
      "description": "Latest news coverage",
      "category": "News",
      "source_id": "broadcastatlas"
    }
  ]
}
```

**调用示例**
```bash
curl -H "X-API-Key: YOUR_API_KEY" \
  "https://iptvepg.8x86.com/api/epg?channel=ABCNewsLive.us@SD&date=2026-12-06"
```

> 频道不存在时返回 `404 {"error":"channel not found"}`；`date` 格式错误返回 `400 {"error":"date must be YYYY-MM-DD"}`。

---

### 3. GET /api/now — 当前与下一节目

返回各频道当前正在播放及下一个节目。

| 参数 | 类型 | 必填 | 说明 |
| --- | --- | --- | --- |
| `region` | string | 否 | 地区筛选，如 `KR`、`CN,US` |
| `limit` | int | 否 | 最多检查多少个频道，1–1000，默认 200 |

**响应示例**
```json
{
  "total": 2,
  "items": [
    {
      "channel": "YTN.kr@SD",
      "name": "YTN",
      "region": "KR",
      "current": {
        "start": "2026-12-07T00:00:00+08:00",
        "end": "2026-12-07T01:00:00+08:00",
        "title": "뉴스",
        "description": "",
        "category": "",
        "source_id": "iptv_epg_kr"
      },
      "next": {
        "start": "2026-12-07T01:00:00+08:00",
        "end": "2026-12-07T02:00:00+08:00",
        "title": "다음 프로그램",
        "description": "",
        "category": "",
        "source_id": "iptv_epg_kr"
      }
    }
  ]
}
```

**调用示例**
```bash
curl -H "X-API-Key: YOUR_API_KEY" \
  "https://iptvepg.8x86.com/api/now?region=KR&limit=2"
```

> `current` 或 `next` 可能为 `null`，表示该时段暂无数据。

---

### 4. GET /api/sources — 数据源状态

返回所有 EPG 数据源的抓取状态、频道数和节目数。无需额外参数。

> 权限：该接口响应中包含上游源站地址、内部错误详情等字段，**不对 `read` Key 开放**；第一版仅本地运维/独立运维入口可访问（不签发 admin API Key）。若后续需要对普通客户端开放，必须先过滤响应字段，且不得改变其他接口的 JSON 结构。

**响应示例**
```json
{
  "total": 142,
  "refreshing": false,
  "items": [
    {
      "id": "epg_pw_cn",
      "name": "epg.pw 中国",
      "url": "https://epg.pw/xmltv/epg_CN.xml.gz",
      "regions": ["CN"],
      "status": "ok",
      "last_fetch": "2026-12-07T00:30:00+08:00",
      "fetched_at": "2026-12-07T00:30:00+08:00",
      "channel_count": 300,
      "program_count": 12000,
      "error": "",
      "enabled": true,
      "interval_minutes": 360
    }
  ]
}
```

**访问方式（第一版）**

公网不提供该接口的 HTTP 路径，运维通过服务器本地 CLI 获取数据源状态。若部署选择独立本地 HTTP 运维入口，示例：

```bash
curl "http://127.0.0.1:<本地运维端口>/api/sources"
```

公网反向代理必须不转发该路径/端口；部署配置需明确写出实际采用的本地访问方式。

> `status` 取值：`ok`（正常）、`error`（失败）、`fetching`/`parsing`（进行中）、`idle`（等待）。`refreshing` 为 true 表示后台正在全量刷新。

---

### 5. POST /api/refresh — 触发全量刷新

手动触发所有数据源的重新抓取。无需请求体。

| 状态码 | 含义 |
| --- | --- |
| `202` | 已接受，刷新任务已在后台启动 |
| `409` | 已有刷新任务在运行，请稍后重试 |
| `401` | API Key 无效或缺失 |
| `403` | Key 有效但无 `refresh` 权限（`read` Key 会返回此状态） |
| `429` | 请求过多，带 `Retry-After` 响应头 |

**响应示例**
```json
{"status": "accepted"}
```

**调用示例**
```bash
curl -X POST -H "X-API-Key: YOUR_API_KEY" \
  "https://iptvepg.8x86.com/api/refresh"
```

---

## 三、通用约定

### 鉴权

所有 `/api/` **实际业务请求**必须在请求头携带：
```
X-API-Key: YOUR_API_KEY
```
不允许通过 URL 查询参数传 Key。缺失或错误返回 `401`，错误体：`{"error":"unauthorized"}`。

Key 按 scope 限制访问范围（第一版不签发 admin API Key，也不存在 `key_admin` scope）：

| scope | 可访问接口 |
| --- | --- |
| `read` | `/api/channels`、`/api/epg`、`/api/now` |
| `refresh` | `POST /api/refresh` |
| `admin` | 第一版不签发 API Key；`/api/sources` 仅本地运维/独立运维入口访问 |

- 普通桌面客户端只使用独立 `read` Key；网页也只允许输入 `read` Key。
- Key 通过服务器本地 CLI 管理，依赖服务器操作系统账户权限，不提供 HTTP Key 管理接口。
- scope/Method 不匹配返回 `403 {"error":"forbidden"}`；`read` Key 调 `/api/refresh`、`/api/sources` 均返回 403。
- 默认每日配额：`read` 10000 次/天、`refresh` 100 次/天；创建 Key 时不传配额会自动使用对应 scope 的默认值，第一版不提供无限制配额。
- 超过每分钟限流或每日配额返回 `429 {"error":"rate limited"}`，响应头带 `Retry-After`（秒）；客户端应按该值退避，不要立即重试。
- IP 白名单默认按 TCP 连接的 `remote_addr` 判断；只有部署配置中明确列出的可信反向代理才允许读取其转发的客户端 IP，任意客户端提交的 `X-Forwarded-For` 不被信任。
- 旧全局 Key 在迁移期内只具备 `read` 权限，且设有明确失效日期；迁移完成后关闭。
- 跨域预检：`OPTIONS /api/*` 不要求 API Key，但只允许受信任 Origin、限定 Method 与 `X-API-Key` 头；预检不进入业务逻辑，实际 GET/POST 仍须鉴权。
- 安全改造只改变鉴权方式与错误码，不改变上述接口的 JSON 响应字段。

### 错误响应格式

所有错误统一为 JSON：
```json
{"error": "错误描述"}
```
常见状态码：`400`（参数错误）、`401`（未授权）、`403`（无权限）、`404`（资源不存在）、`409`（冲突）、`429`（请求过多，带 `Retry-After`）、`500`（服务内部错误）。

### 时间与时区

- 所有 `start`、`end` 字段均为 ISO 8601 格式，带 `+08:00` 时区偏移。
- `/api/epg` 的 `date` 按服务器本地日期（UTC+8）解释。
- 同一节目在源中若存在相差数秒的重复记录，已按「分钟 + 标题」去重，仅保留一条。

### 分页与限制

- `limit` 仅在 `/api/channels` 和 `/api/now` 中有效。
- `/api/channels` 默认 200、最大 1000；`/api/now` 默认 200、最大 1000。
- 超出范围返回 `400 {"error":"limit must be between 1 and 1000"}`。

### 地区代码

常见地区：`CN`（中国）、`HK`（中国香港）、`MO`（中国澳门）、`TW`（中国台湾）、`US`（美国）、`JP`（日本）、`KR`（韩国）、`QA`（卡塔尔）等。完整列表可通过 `/api/channels` 返回项的 `region` 字段汇总获得。

---

## 四、Python 调用示例

```python
import os
import requests

BASE = "https://iptvepg.8x86.com"
API_KEY = os.environ["EPG_API_KEY"]
HEADERS = {"X-API-Key": API_KEY}

# 搜索频道
channels = requests.get(
    f"{BASE}/api/channels",
    headers=HEADERS,
    params={"region": "US", "q": "ABC News Live", "limit": 5},
    timeout=30,
).json()

# 查询节目表
epg = requests.get(
    f"{BASE}/api/epg",
    headers=HEADERS,
    params={"channel": "ABCNewsLive.us@SD", "date": "2026-12-06"},
    timeout=30,
).json()

print(channels["total"], epg["items"][0]["title"])
```

---

## 五、Web 访问

浏览器打开 `https://iptvepg.8x86.com/`，在页面顶部输入你自己的 `read` Key（示例写作 `YOUR_API_KEY`）后即可浏览频道与节目表。Key 仅保存在浏览器本地（`localStorage`），不会随页面下发。

> 安全说明：页面不接受 `refresh` / `admin` Key；页面应配置严格 Content-Security-Policy、不加载不必要的第三方脚本、避免不可信 HTML 直接插入页面（XSS 可读取 `localStorage`），并提供“清除本地 Key”操作。若网页与 API 跨域，只允许受信任 Origin，禁止对认证请求使用允许任意 Origin 的 CORS 配置；`OPTIONS` 预检不要求 Key 但受同一 Origin 白名单约束。
