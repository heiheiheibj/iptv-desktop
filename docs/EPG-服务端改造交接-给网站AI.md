# EPG Flask 服务端 API Key 安全改造交接说明（给网站 AI）

> 面向：负责 EPG Flask API 服务端（独立项目，不在 `d:/iptv` 仓库中）的 AI。
> 权威规格：`d:/iptv/docs/时移检测与API-Key安全改造-开发文档.md` v0.4 第 12–22、25、26 节。
> 接口现状参考：`d:/iptv/docs/API-使用说明.md`。
> 任务目标：把“所有客户端共用一个 `X-API-Key`”改造成“每客户端独立只读 Key、可吊销、可限流、可追踪”，同时**不改变任何现有接口的 JSON 响应结构**。

---

## 0. 边界与禁止事项

你现在负责的是 **Flask 服务端**；桌面客户端（`.NET`）部分已经由另一个 AI 在 `d:/iptv` 中改完，**不要修改 `d:/iptv` 下的任何代码**，也不要把 Flask 服务端搬进桌面客户端。

禁止：

1. 禁止改变 `/api/channels`、`/api/epg`、`/api/now`、`/api/sources`、`/api/refresh` 的成功响应 JSON 字段；只允许改请求头、鉴权与错误码。
2. 禁止创建 `key_admin` scope 或 `epg_key_admin_` 前缀的 Key；它没有任何接口可调用。
3. 禁止第一版签发 `admin` API Key；`/api/sources` 不作为公网 API。
4. 禁止把真实 Key、Pepper、原始 URL 中的 Token 写进文档或日志。
5. 禁止在响应/日志中暴露 Key 明文：`list` 只显示 `key_prefix`，日志只显示前缀。
6. 禁止用内存计数器做默认限流（多 worker 会放大配额）；禁止“读取旧值 → 加一 → 写回”。
7. 禁止信任任意客户端提交的 `X-Forwarded-For`。

---

## 1. 实施顺序（严格遵守依赖）

### 阶段一：接口盘点与兼容性准备（不建表、不写中间件）

1. 列出 Flask 当前**全部** `/api/*` 路由、HTTP Method、调用方与 Key 使用位置。已知接口：
   - `GET /api/channels`、`GET /api/epg`、`GET /api/now`、`GET /api/sources`、`POST /api/refresh`。
2. 确认 `/api/refresh` 是否还有定时任务、网页或其他脚本调用；确认网页之外的客户端。
3. 确认所有接口的成功 JSON 结构，改造前后逐字段对比，不得变化。
4. 文档中的真实 Key 全部改为 `YOUR_API_KEY`；Python 示例改为从环境变量读 `EPG_API_KEY`。
5. 建立接口→scope 白名单（见第 4 节），确认 `/api/sources` 不进 `read`。
6. 明确旧 Key 迁移策略：迁移期只给 `read`，设失效日期，记录按 Key/接口的调用统计。
7. 确定数据库迁移与回滚方案；确认部署环境 SQLite ≥ 3.35.0。
8. 明确 CORS 白名单与 `OPTIONS` 预检处理方式。

> 阶段一不写鉴权中间件：中间件需要读取 Key 数据库，必须先有表和记录。

### 阶段二：服务端认证基础设施

按以下顺序实现：建表 → Key 生成/HMAC/校验 → 本地 CLI → scope 中间件 → 旧 Key 只读兼容 → 双计数原子限流 → 429/`Retry-After` → 日志脱敏 → OPTIONS CORS → 可信代理 IP → `/api/sources` 本地化 → 服务端测试。

---

## 2. 数据库表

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
CREATE INDEX IF NOT EXISTS idx_counter_window ON api_key_counters(kind, window_start);
```

字段约定：

- 时间统一 UTC ISO-8601；`used_day`/窗口按 UTC 时间对齐，全局一致。
- `ip_allowlist` 为空表示不限制 IP。
- `quota_per_day` **不允许 NULL**。默认值：`read = 10000`、`refresh = 100`；第一版不提供“无限制”。CLI 不传 `--quota-per-day` 时必须按 scope 自动填默认值。已有数据升级时先回填默认值再加 NOT NULL 约束。
- `enabled = 0` 临时禁用，可重新启用；`revoked_at` 非空永久吊销，`enable` 必须拒绝。两者同时存在以 `revoked_at` 优先。
- `api_key_events` 记录 `created`/`disabled`/`enabled`/`revoked`/`rate_limited`；`detail` 可记接口路径，不得记完整 Key 或 URL 中 Token。

---

## 3. Key 生成、Hash 与 CLI

格式与熵：

```text
epg_read_<base64url(32 random bytes)>
epg_refresh_<base64url(32 random bytes)>
```

- 32 随机字节（约 256 bit 熵），用密码学安全随机数。
- `key_hash = HMAC_SHA256(EPG_KEY_PEPPER, raw_key)`；`EPG_KEY_PEPPER` 独立生成的高强度随机秘密，从环境变量读取，**不与数据库同目录**，不进代码库。Pepper 丢失需全部重签；轮换需新旧双 Pepper 过渡。
- `key_prefix` 只用于日志检索和 CLI 展示，**不是身份标识**；鉴权按完整 Key 的 Hash 查唯一索引。
- `hmac.compare_digest` 只在应用层直接比较两个 Hash/签名时使用；按 Hash 查索引不需要对每个请求额外做常量时间比较。

本地 CLI（依赖服务器 OS 账户权限，不依赖 API Key）：

```bash
python manage_keys.py create --scope read --name "desktop-001"
python manage_keys.py create --scope read --name "desktop-002" --quota-per-day 10000 --expires 2027-12-31
python manage_keys.py create --scope refresh --name "timer-refresh"
python manage_keys.py list
python manage_keys.py revoke <key_id>
python manage_keys.py enable <key_id>
python manage_keys.py disable <key_id>
```

- `create` 成功后**只打印一次完整 Key**；`list` 只显示 `key_prefix`。
- `create --scope admin` 第一版应拒绝执行；不提供 HTTP Key 管理接口/网页。
- 删除 Key 用 `revoked_at` 标记，不做物理删除。

---

## 4. 权限白名单（必须按此实现）

| 接口 | `read` | `refresh` | `admin` |
|---|---|---|---|
| `GET /api/channels` | 允许 | 拒绝 | 按需 |
| `GET /api/epg` | 允许 | 拒绝 | 按需 |
| `GET /api/now` | 允许 | 拒绝 | 按需 |
| `POST /api/refresh` | 拒绝 | 允许 | 按需 |
| `GET /api/sources` | 拒绝 | 拒绝 | 仅本地运维/独立入口，不作为公网 API |

`admin` 第一版不签发 API Key，只作为 schema/白名单中的运维标记；不要让它默认拥有所有接口。

---

## 5. 鉴权中间件处理顺序

对**每个实际业务请求**（`OPTIONS` 除外）：

```text
1. 读取 X-API-Key 请求头（不接受 URL 查询参数）；缺失 → 401 {"error":"unauthorized"}
2. key_hash = HMAC_SHA256(EPG_KEY_PEPPER, raw_key)，按 hash 查 api_keys 唯一索引
3. 未找到 → 401；enabled=0 / revoked_at 非空 / expires_at 过期 → 401
4. 按第 4 节白名单检查 scope 与 Method，不匹配 → 403 {"error":"forbidden"}
5. 按第 8 节规则取客户端 IP；不在 ip_allowlist → 403
6. 在同一事务内检查分钟限流 + 每日配额（第 6 节）；任一超限 → 回滚 → 429 + Retry-After
7. 两项均未超限：原子递增两个计数并提交；更新 last_used_at
8. 放行到业务接口
```

状态码：`401` Key 缺失/错误/过期/吊销；`403` 无权限；`429` 请求过多（带 `Retry-After` 秒）；`404`/`400`/`409` 保持现有语义。

**OPTIONS 预检单独处理（不要求 Key）：**

- 浏览器跨域发送 `X-API-Key` 会先发 `OPTIONS`，若预检也要求 Key，浏览器会在真正 GET 前被拦截。
- `OPTIONS /api/*` 由独立 CORS 层处理：校验 `Origin` 在受信任白名单内，严格限制 `Allow-Methods` 和 `Allow-Headers`（仅 `Content-Type`、`X-API-Key` 等必要头），返回 204/200，**不进入业务逻辑、不计入配额**。
- 禁止 `Access-Control-Allow-Origin: *` 配合认证请求；禁止反射任意 Origin。
- 所有实际 GET/POST 仍必须完整鉴权。

---

## 6. 限流与配额（最容易写错的部分）

窗口口径：**固定窗口，不是滑动窗口**。`api_key_counters` 按 `(key_id, kind, window_start)` 分桶，`window_start` 对齐到分钟/日的 UTC 时间；`Retry-After` 为当前窗口剩余秒数。

初始值（保护阈值，上线后按日志调整）：

| 项目 | 每分钟 | 每日 |
|---|---|---|
| `read` | 60 | 10000 |
| `refresh` | 2 | 100 |
| `admin`（不签发，仅预留） | 120 | 50000 |

**部署要求 SQLite ≥ 3.35.0**（`INSERT ... RETURNING` 自该版本起可用）。低于要求时拒绝启动，或改用不依赖 RETURNING 的等效写法。

分钟与每日配额**必须在同一个事务中检查**，流程固定：

```text
1. BEGIN IMMEDIATE 开启写事务
2. 读取当前分钟计数与每日计数（不存在按 0），先不递增
3. 任一超限 → ROLLBACK，两个计数都不递增 → 429 + Retry-After
   回滚后单独写 api_key_events 的 rate_limited 事件（不进限流事务）
4. 两项均未超限 → 原子递增两个计数并提交
5. 提交成功后才进入业务接口逻辑
```

关键约束：

- 仅靠 `INSERT ... ON CONFLICT DO UPDATE` 的原子递增**不能**避免“两个请求都先读到 59、都判断未超、都递增到 61”，必须依赖事务隔离与超限回滚。
- 绝不允许“分钟计数已递增、随后发现每日配额超限”的半提交状态。
- `busy_timeout` 建议 5000ms；对 `SQLITE_BUSY` 有限重试（如 3 次带小抖动），重试必须在**整个事务层面**重来。
- 定期清理过期的 `api_key_counters`（保留 2 天即可）。
- 多实例部署改用 Redis 等共享限流存储，同一套固定窗口规则，仍在同一原子操作中检查两个计数。
- 必须有多 worker 并发测试：同一 Key 并发下最终计数不超阈值；特别验证“分钟未超但每日已超”时分钟计数不增加。

---

## 7. 旧 Key 迁移（安全关键）

服务端用环境变量注入旧 Key（如 `EPG_LEGACY_KEY`，真实值不得写进文档）：

1. **迁移期旧 Key 只映射为 `read`，绝不映射为 `admin` 或 `refresh`**。
2. 旧 Key 用 `api_keys` 中独立记录标记（如 `name='legacy'`），便于统计。
3. 每次使用写脱敏警告日志：`legacy api key used scope=read`。
4. 设置明确失效日期（如 `EPG_LEGACY_KEY_EXPIRES_AT`），到期无条件失效。
5. 按 Key、按接口统计调用量与时间；7 天只是最短观察期，不是唯一判据，需结合客户端活跃周期决定下线。
6. 旧版客户端若确实要调 `/api/refresh`，必须先核查现有调用情况，**不能默认给旧 Key 开通 `refresh`**。

---

## 8. 客户端 IP 与 `/api/sources`

IP 白名单取值规则：

- 默认只用 TCP 连接的 `remote_addr`；不信任任何客户端自报的 `X-Forwarded-For`。
- 只有部署配置中**明确列出可信反向代理**时，才允许读取其转发的客户端 IP；可信代理列表由配置指定（IP/CIDR）。
- 无法确定真实 IP（多层代理未完整配置）时按不匹配处理（403），不要默认放行。

`/api/sources` 第一版机制（二选一，必须在部署配置中写明）：

1. **本地 CLI**（推荐）：运维在本地读取数据源状态，不经 HTTP；
2. **独立本地 HTTP 入口**：Flask 额外监听 `127.0.0.1` 的独立端口/独立 app，公网反向代理必须不转发该路径/端口（返回 404 或不转发）。

公网 Flask 路由 `/api/sources` 默认移除；不能只靠“admin scope”判断，因为第一版根本不签发 admin Key。若将来确需向客户端开放，必须先过滤字段（只保留 `name`/`status`/`last_update` 等），且不能改变其他接口的 JSON 结构。

---

## 9. 日志脱敏

- 禁止输出完整 Key、Pepper、认证头明文、原始 URL 中的动态 Token。
- 只记录 `key_prefix`（如 `epg_read_abcd1234efgh`）。
- `429` 审计事件在事务回滚后写入，不污染正常计数。

---

## 10. 验收清单（逐条实测并留痕）

1. 不带 Key → `/api/channels` 返回 `401`。
2. 错误 Key → `401`；被吊销 Key → 立即 `401`；过期 Key → `401`。
3. `read` Key 可调 `channels`/`epg`/`now`；调 `/api/refresh`、`/api/sources` → `403`。
4. `refresh` Key 只能调 `/api/refresh`。
5. 无 `key_admin` scope 与 `epg_key_admin_` Key；第一版不签发 admin Key。
6. `OPTIONS /api/*`：不受信任 Origin/Method/Header 被拒绝；受信任预检返回 204/200 且不要求 Key、不进业务逻辑；实际 GET/POST 仍全部鉴权。
7. 超配额/限流 → `429` 且带 `Retry-After`；超限请求两个计数都不增加。
8. 分钟未超但每日已超时，事务回滚，分钟计数保持不增加（多 worker 并发实测）。
9. 非可信 `X-Forwarded-For` 不影响 IP 白名单判定；只有配置中的可信代理转发头生效。
10. `manage_keys.py create` 不传配额时按 scope 写默认 10000/100；`quota_per_day` 无 NULL；`enable` 无法恢复已吊销 Key。
11. 旧 Key 迁移期只能调 `read` 接口，有警告日志与统计，且有明确失效日期。
12. 公网访问 `/api/sources` 返回 404/不转发；本地 CLI/本地入口可获取状态。
13. 日志与文档中都找不到完整 Key 或真实 Key 明文。
14. 部署环境 SQLite 版本满足 ≥ 3.35.0（或有等效实现）。
15. **改造前后所有接口成功响应的 JSON 结构逐字段一致**。

---

## 11. 完成后回传

请回传：修改文件清单、数据库迁移脚本、CLI 用法、上述 15 条的实测结果（含失败项及原因）、以及任何与桌面客户端契约不一致的发现。不要在未核查服务端实际代码前声称已完成——本文章的接口清单来自文档，必须以你项目里的真实路由为准。
