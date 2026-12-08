<p align="center">
  <img src="https://raw.githubusercontent.com/TokeyZz/Pulsar/main/Pulsar/images/icon.png" width="160" height="160" />
</p>

# Pulsar(EXTRA)

基于 [Drovolon/Pulsar](https://github.com/Drovolon/Pulsar) 二次开发的增强版 FFXIV Dalamud 音乐同步插件（作者：**Drovolon/采购(爆改)**），需配合 Lightless 等支持 Pulsar IPC 的同步插件使用。

> 播主和听众均需安装 Pulsar(EXTRA) 才能收听实时内录流；如果听众只装了原版 Pulsar，依然能正常兼容、不会崩溃。

---

## 对比原版 Pulsar 新增功能

1. **全新工作室级 UI 与 4 款无边框桌面级悬浮控制条**：重制全部界面与自定义微动画控件（7 套精选配色主题 + 可视化色卡预览），提供 **灵动胶囊**（360° 顺时针环形进度环）、**黑胶唱片台**（真实旋转封面黑胶唱片 + 卡拉 OK 实时滚动歌词）、**极简无框**（静置零边框、悬停磨砂浮现）与 **极光流光玻璃**（封面取色音频呼吸渐变 + 360° 环形进度环）4 种悬浮形态。
2. **专辑封面双端同步与封面主色动态氛围灯**：播主与听众双端自动同步专辑封面（复用现有中继通道、无需升级中继），并通过原生 GDI+ 提取封面主色实时驱动悬浮控制条与主窗口 Hero 卡片动态变色；内置正规音乐 CDN 域名白名单防 SSRF 沙箱。
3. **32-bit 浮点 Hi-Fi 音质引擎（最高 510 kbps）**：全链路 **48 kHz 32-bit IEEE Float** 采集 → Opus 满血音乐编码（`Complexity=10` / `MUSIC` / `Fullband` / VBR，支持 `128k / 192k / 256k / 384k / 510k`，默认 `256 kbps`）→ 32-bit 浮点解码，配备 C¹ 透明软限幅、5ms 淡入防爆音以及可选自动增益补偿开关（默认纯净原声直出）。
4. **实时进程内录（Live Capture）与 30 秒静音休眠**：无需下载本地音频文件，自动捕获 **QQ 音乐 / 网易云音乐 / Apple Music / 波点音乐** 或任意指定 Windows 软件的声音（WASAPI Process Loopback，不混入游戏音效或语音），支持多播放器防抢麦粘性锁定、暂停自动无缝切换、**连续静音 30 秒自动休眠省流**（歌曲淡出绝不误休眠），并支持在插件内直接查看 **Cloudflare 官方今日真实额度**。
5. **实时流网络代理与全自动房间**：房间号由本地角色哈希全自动生成并支持 409 冲突避让；在「设置」页统一配置系统代理或自定义 HTTP / SOCKS5 代理（播主与听众双端生效，内置一键连通性测试）。
6. **3D 实时歌词投影与全链路性能优化**：支持 QQ 音乐 QRC / 网易云 YRC / 酷我波点 / LRCLIB 逐字卡拉 OK 高亮与翻译、头顶横向与身体两侧竖排 4 种布局；Zero-GC 音频解码、3D 歌词排版缓存与防残留看门狗机制，高帧率运行丝滑无负担。

---

## 插件安装方法（一键安装源）

1. 游戏内输入 `/xlsettings`，打开 **实验性（Experimental）** 标签页；
2. 在 **自定义插件库（Custom Plugin Repositories）** 中添加以下地址并点击 `+` 保存：
   ```
   https://raw.githubusercontent.com/TokeyZz/DalamudPlugins/main/repo.json
   ```
3. 输入 `/xlplugins` 搜索 **Pulsar(EXTRA)** 安装即可（若此前安装过原版 Pulsar，请先卸载原版）；
4. 游戏内输入 `/pulsar` 打开主界面。

### 网络代理设置（国内用户必看）

如果直连 Cloudflare Workers 中继不稳定或连不上，请打开 `/pulsar` → **「设置」** → **「实时流网络代理」**：
* **跟随系统代理（推荐）**：电脑开了 Clash / v2rayN 系统代理即可直接生效；
* **自定义代理（HTTP / SOCKS5）**：手动填写本地代理地址，例如 `http://127.0.0.1:7890`（Clash）或 `socks5://127.0.0.1:10808`（v2rayN），支持可选用户名密码；
* 点击 **「测试连通性」** 看到绿色提示即代表代理已通（播主推流和听众收听都会自动走该代理）。

---

## 自建免费 Cloudflare Workers 中继部署教程（含完整源码）

实时内录的「中继服务器模式」需要一个 WebSocket 转发节点。本项目的转发端专门适配了 **Cloudflare Workers 免费套餐（Free Plan）** + SQLite Durable Objects + WebSocket Hibernation API：

* **费用**：**完全免费**（不需要绑卡购买付费套餐，无人播歌时自动休眠、零消耗）；
* **容量**：单房间轻松支撑 **50~100+ 人同时在线收听**，免费额度每天约支持 **28 小时活跃推流**（多人同房共享同一份时长，非常适合亲友小圈子 / 部队活动）。

### 准备工作

1. 注册并登录一个 [Cloudflare 账号](https://dash.cloudflare.com/)；
2. 电脑安装 [Node.js（LTS 18/20/22/24 均可）](https://nodejs.org/)；
3. 如果国内命令行无法直连 Cloudflare API，请先开启本地代理工具（如 Clash / v2rayN）。

### 方式一：直接克隆本仓库部署（最省事）

打开 PowerShell 执行：

```powershell
git clone https://github.com/TokeyZz/Pulsar.git
cd Pulsar\Pulsar.Relay.CfWorker

# Windows PowerShell 建议使用 npm.cmd / npx.cmd，避免系统脚本执行策略拦截
npm.cmd install

# （可选）如果命令行需要走代理，替换成你的本地 HTTP 代理端口：
# $env:HTTPS_PROXY = "http://127.0.0.1:7890"

# 登录 Cloudflare（会自动打开浏览器点击 Allow 授权）
npx.cmd wrangler login

# 一键部署到 Cloudflare Workers
npx.cmd wrangler deploy
```

### 方式二：不克隆仓库，复制源码手动部署

新建一个空文件夹（例如 `pulsar-relay`），按以下目录结构创建 4 个文件：

```text
pulsar-relay/
├── package.json
├── tsconfig.json
├── wrangler.toml
└── src/
    └── index.ts
```

<details>
<summary><strong>点击展开：1. <code>wrangler.toml</code> 完整源码</strong></summary>

```toml
name = "pulsar-music"
main = "src/index.ts"
compatibility_date = "2026-01-01"

[durable_objects]
bindings = [
  { name = "ROOMS", class_name = "AudioRoom" }
]

[[migrations]]
tag = "v1"
new_sqlite_classes = ["AudioRoom"]
```

> 说明：`new_sqlite_classes` 是 Cloudflare 免费套餐使用 Durable Objects 的必需配置，请勿改成 `new_classes`。你可以按需修改第一行的 `name = "pulsar-music"` 来自定义子域名。

</details>

<details>
<summary><strong>点击展开：2. <code>package.json</code> 完整源码</strong></summary>

```json
{
  "name": "pulsar-music-relay",
  "version": "1.0.0",
  "private": true,
  "scripts": {
    "dev": "wrangler dev",
    "deploy": "wrangler deploy",
    "typecheck": "tsc --noEmit"
  },
  "devDependencies": {
    "@cloudflare/workers-types": "^5.20261127.1",
    "typescript": "^5.7.0",
    "wrangler": "^4.0.0"
  }
}
```

</details>

<details>
<summary><strong>点击展开：3. <code>tsconfig.json</code> 完整源码</strong></summary>

```json
{
  "compilerOptions": {
    "target": "ES2022",
    "module": "ESNext",
    "moduleResolution": "Bundler",
    "lib": ["ES2022"],
    "types": ["@cloudflare/workers-types"],
    "strict": true,
    "noEmit": true,
    "skipLibCheck": true
  },
  "include": ["src/**/*.ts"]
}
```

</details>

<details>
<summary><strong>点击展开：4. <code>src/index.ts</code> 完整源码（可直接复制使用）</strong></summary>

```ts
import { DurableObject } from "cloudflare:workers";

export interface Env {
  ROOMS: DurableObjectNamespace<AudioRoom>;
  /** Optional shared secret set via `wrangler secret put RELAY_TOKEN` to restrict who can publish or query quota. */
  RELAY_TOKEN?: string;
  /** Optional Cloudflare Account ID set via `wrangler secret put CF_ACCOUNT_ID` for official daily quota reporting on GET /quota. */
  CF_ACCOUNT_ID?: string;
  /** Optional read-only Cloudflare API Token (Account Analytics: Read) set via `wrangler secret put CF_API_TOKEN` for GET /quota. */
  CF_API_TOKEN?: string;
}

interface SocketAttachment {
  role: "pub" | "sub";
  key?: string;
}

interface QuotaMetric {
  used: number;
  limit: number;
}

interface QuotaResponsePayload {
  ok: boolean;
  configured: boolean;
  plan?: "free";
  periodStartUtc?: string;
  resetsAtUtc?: string;
  fetchedAtUtc?: string;
  workersRequests?: QuotaMetric;
  doRequests?: QuotaMetric;
  doDurationGbSeconds?: QuotaMetric;
  error?: string;
}

interface GraphQlQuotaData {
  viewer?: {
    accounts?: Array<{
      workers?: Array<{ sum?: { requests?: number } }>;
      doInvocations?: Array<{
        dimensions?: { type?: string };
        sum?: { requests?: number };
      }>;
      doPeriodic?: Array<{
        sum?: {
          duration?: number;
          activeTime?: number;
          inboundWebsocketMsgCount?: number;
        };
      }>;
    }>;
  };
}

interface GraphQlResponse {
  data?: GraphQlQuotaData;
  errors?: Array<{ message?: string }>;
}

const MAX_ROOM_ID_LEN = 64;
const ROOM_ID_PATTERN = /^[A-Za-z0-9_-]+$/;

// Cloudflare Workers Free Plan daily limits (reset at 00:00 UTC)
const FREE_WORKERS_REQUESTS_LIMIT = 100_000;
const FREE_DO_REQUESTS_LIMIT = 100_000;
const FREE_DO_DURATION_GBS_LIMIT = 13_000;
const QUOTA_CACHE_TTL_MS = 60_000;

let quotaCache: { expiresAt: number; payload: QuotaResponsePayload } | null = null;

const QUOTA_QUERY_FULL = `
query DailyQuota($accountTag: String!, $start: Time!, $end: Time!) {
  viewer {
    accounts(filter: { accountTag: $accountTag }) {
      workers: workersInvocationsAdaptive(
        limit: 10000
        filter: { datetime_geq: $start, datetime_lt: $end }
      ) {
        sum {
          requests
        }
      }
      doInvocations: durableObjectsInvocationsAdaptiveGroups(
        limit: 10000
        filter: { datetime_geq: $start, datetime_lt: $end }
      ) {
        dimensions {
          type
        }
        sum {
          requests
        }
      }
      doPeriodic: durableObjectsPeriodicGroups(
        limit: 10000
        filter: { datetime_geq: $start, datetime_lt: $end }
      ) {
        sum {
          duration
          activeTime
          inboundWebsocketMsgCount
        }
      }
    }
  }
}`;

const QUOTA_QUERY_FALLBACK = `
query DailyQuotaFallback($accountTag: String!, $start: Time!, $end: Time!) {
  viewer {
    accounts(filter: { accountTag: $accountTag }) {
      workers: workersInvocationsAdaptive(
        limit: 10000
        filter: { datetime_geq: $start, datetime_lt: $end }
      ) {
        sum {
          requests
        }
      }
      doInvocations: durableObjectsInvocationsAdaptiveGroups(
        limit: 10000
        filter: { datetime_geq: $start, datetime_lt: $end }
      ) {
        sum {
          requests
        }
      }
      doPeriodic: durableObjectsPeriodicGroups(
        limit: 10000
        filter: { datetime_geq: $start, datetime_lt: $end }
      ) {
        sum {
          activeTime
        }
      }
    }
  }
}`;

async function runGraphQl(
  apiToken: string,
  query: string,
  variables: Record<string, string>,
): Promise<GraphQlResponse> {
  const resp = await fetch("https://api.cloudflare.com/client/v4/graphql", {
    method: "POST",
    headers: {
      Authorization: `Bearer ${apiToken}`,
      "Content-Type": "application/json",
    },
    body: JSON.stringify({ query, variables }),
  });

  if (!resp.ok) {
    const bodyText = await resp.text().catch(() => "");
    throw new Error(`Cloudflare GraphQL HTTP ${resp.status}: ${bodyText.slice(0, 180)}`);
  }

  return (await resp.json()) as GraphQlResponse;
}

async function fetchOfficialDailyQuota(env: Env, bypassCache: boolean): Promise<QuotaResponsePayload> {
  const accountId = env.CF_ACCOUNT_ID?.trim();
  const apiToken = env.CF_API_TOKEN?.trim();
  if (!accountId || !apiToken) {
    return {
      ok: true,
      configured: false,
      error: "CF_ACCOUNT_ID or CF_API_TOKEN not configured on relay",
    };
  }

  const nowMs = Date.now();
  if (!bypassCache && quotaCache && quotaCache.expiresAt > nowMs) {
    return quotaCache.payload;
  }

  const now = new Date(nowMs);
  const startOfUtcDay = new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate(), 0, 0, 0));
  const nextResetUtc = new Date(startOfUtcDay.getTime() + 86_400_000);
  const vars = {
    accountTag: accountId,
    start: startOfUtcDay.toISOString(),
    end: now.toISOString(),
  };

  let gql = await runGraphQl(apiToken, QUOTA_QUERY_FULL, vars);
  if (gql.errors && gql.errors.length > 0 && !gql.data?.viewer?.accounts) {
    const fallback = await runGraphQl(apiToken, QUOTA_QUERY_FALLBACK, vars);
    if (fallback.data?.viewer?.accounts) {
      gql = fallback;
    }
  }

  if (gql.errors && gql.errors.length > 0 && !gql.data?.viewer?.accounts) {
    const msg = gql.errors.map((e) => e.message ?? "GraphQL error").join("; ");
    return {
      ok: false,
      configured: true,
      error: msg,
    };
  }

  const account = gql.data?.viewer?.accounts?.[0];
  let workersRequests = 0;
  for (const row of account?.workers ?? []) {
    workersRequests += Number(row.sum?.requests ?? 0);
  }

  let doDirectRequests = 0;
  let doHibernationRawMsgs = 0;
  for (const row of account?.doInvocations ?? []) {
    const reqs = Number(row.sum?.requests ?? 0);
    if (row.dimensions?.type === "hibernation") {
      doHibernationRawMsgs += reqs;
    } else {
      doDirectRequests += reqs;
    }
  }

  let durationGbsSum = 0;
  let hasOfficialDuration = false;
  let activeTimeUs = 0;
  let inboundWsMsgs = 0;
  for (const row of account?.doPeriodic ?? []) {
    if (typeof row.sum?.duration === "number") {
      durationGbsSum += row.sum.duration;
      hasOfficialDuration = true;
    }
    activeTimeUs += Number(row.sum?.activeTime ?? 0);
    inboundWsMsgs += Number(row.sum?.inboundWebsocketMsgCount ?? 0);
  }

  // Incoming WebSocket messages (both Hibernation and standard) count at 20:1 toward DO request quota.
  const doRequests = doDirectRequests + Math.ceil((doHibernationRawMsgs + inboundWsMsgs) / 20);
  // Prefer Cloudflare's official weighted duration (GB-s); fall back to activeTime (us) * 0.128 GB.
  const rawGbs = hasOfficialDuration ? durationGbsSum : (activeTimeUs / 1_000_000) * 0.128;
  const doDurationGbSeconds = Math.round(rawGbs * 100) / 100;

  const payload: QuotaResponsePayload = {
    ok: true,
    configured: true,
    plan: "free",
    periodStartUtc: startOfUtcDay.toISOString(),
    resetsAtUtc: nextResetUtc.toISOString(),
    fetchedAtUtc: now.toISOString(),
    workersRequests: { used: workersRequests, limit: FREE_WORKERS_REQUESTS_LIMIT },
    doRequests: { used: doRequests, limit: FREE_DO_REQUESTS_LIMIT },
    doDurationGbSeconds: { used: doDurationGbSeconds, limit: FREE_DO_DURATION_GBS_LIMIT },
  };

  quotaCache = { expiresAt: nowMs + QUOTA_CACHE_TTL_MS, payload };
  return payload;
}

/**
 * Stateful WebSocket audio relay room backed by SQLite Durable Objects (Free-plan compatible).
 * Uses the WebSocket Hibernation API so idle or silence-hibernated rooms consume zero duration quota.
 *
 * Routes:
 *   GET /                         -> Health JSON
 *   GET /quota                    -> Official Cloudflare daily Free-plan quota JSON (if CF_ACCOUNT_ID + CF_API_TOKEN set)
 *   WS  /pub/:roomId?key=...      -> Broadcaster uploads framed Opus batches
 *   WS  /sub/:roomId              -> Listeners receive broadcasted Opus batches
 */
export class AudioRoom extends DurableObject<Env> {
  private lastMeta: ArrayBuffer | null = null;

  async fetch(request: Request): Promise<Response> {
    const url = new URL(request.url);
    const upgradeHeader = request.headers.get("Upgrade");
    if (!upgradeHeader || upgradeHeader.toLowerCase() !== "websocket") {
      if (url.pathname.endsWith("/status")) {
        return Response.json({
          publishers: this.ctx.getWebSockets("pub").length,
          subscribers: this.ctx.getWebSockets("sub").length,
        });
      }
      return new Response("Expected WebSocket upgrade", { status: 426 });
    }

    const segments = url.pathname.split("/").filter(Boolean);
    const role = segments[0];
    if (role !== "pub" && role !== "sub") {
      return new Response("Invalid role; use /pub/:roomId or /sub/:roomId", { status: 400 });
    }

    const key = url.searchParams.get("key") ?? "";

    if (role === "pub") {
      // Optional global publish secret (if configured via `wrangler secret put RELAY_TOKEN`)
      if (this.env.RELAY_TOKEN) {
        const token = url.searchParams.get("token") ?? request.headers.get("X-Relay-Token") ?? "";
        if (token !== this.env.RELAY_TOKEN) {
          return new Response("Forbidden: invalid relay token", { status: 403 });
        }
      }

      // If another publisher is active with a different room key, reject hijack attempts.
      const existingPubs = this.ctx.getWebSockets("pub");
      for (const existing of existingPubs) {
        const meta = existing.deserializeAttachment() as SocketAttachment | null;
        if (meta?.key && meta.key !== key) {
          return new Response("Room already active with a different key", { status: 409 });
        }
        try {
          existing.close(1000, "Replaced by newer publisher connection");
        } catch {
          // ignore close errors
        }
      }
    }

    const pair = new WebSocketPair();
    const [client, server] = Object.values(pair);

    this.ctx.acceptWebSocket(server, [role]);
    const attachment: SocketAttachment = role === "pub" ? { role, key } : { role };
    server.serializeAttachment(attachment);

    // Send latest metadata frame (packet type 0x03) if a listener joins mid-stream.
    if (role === "sub" && this.lastMeta) {
      try {
        server.send(this.lastMeta);
      } catch {
        // ignore send failure
      }
    }

    return new Response(null, { status: 101, webSocket: client });
  }

  webSocketMessage(ws: WebSocket, message: string | ArrayBuffer): void {
    const attachment = ws.deserializeAttachment() as SocketAttachment | null;
    if (attachment?.role !== "pub") {
      // Subscribers are receive-only; ignore incoming frames.
      return;
    }

    if (message instanceof ArrayBuffer) {
      const view = new Uint8Array(message);
      if (view.byteLength === 0) return;

      // Packet type 0x02 = publisher keepalive ping; do not fan out to listeners.
      if (view[0] === 0x02) return;

      // Packet type 0x03 = stream metadata snapshot; cache for late-joining listeners.
      if (view[0] === 0x03) {
        this.lastMeta = message.slice(0);
      }

      const subscribers = this.ctx.getWebSockets("sub");
      for (const sub of subscribers) {
        try {
          sub.send(message);
        } catch {
          try {
            sub.close(1011, "Send failed");
          } catch {
            // ignore
          }
        }
      }
    }
  }

  webSocketClose(ws: WebSocket): void {
    const attachment = ws.deserializeAttachment() as SocketAttachment | null;
    if (attachment?.role === "pub") {
      this.lastMeta = null;
    }
  }

  webSocketError(ws: WebSocket): void {
    try {
      ws.close(1011, "WebSocket error");
    } catch {
      // ignore
    }
  }
}

export default {
  async fetch(request: Request, env: Env): Promise<Response> {
    const url = new URL(request.url);
    const segments = url.pathname.split("/").filter(Boolean);

    if (segments.length === 0) {
      return Response.json({
        ok: true,
        service: "pulsar-live-relay",
        protocolVersion: 1,
        quotaConfigured: Boolean(env.CF_ACCOUNT_ID?.trim() && env.CF_API_TOKEN?.trim()),
        usage: {
          publish: "wss://<host>/pub/<roomId>?key=<optionalRoomKey>",
          subscribe: "wss://<host>/sub/<roomId>",
          quota: "https://<host>/quota",
        },
      });
    }

    if (segments.length === 1 && segments[0] === "quota") {
      if (env.RELAY_TOKEN) {
        const token = url.searchParams.get("token") ?? request.headers.get("X-Relay-Token") ?? "";
        if (token !== env.RELAY_TOKEN) {
          return Response.json(
            { ok: false, configured: false, error: "Forbidden: invalid relay token" },
            { status: 403 },
          );
        }
      }

      try {
        const bypassCache = url.searchParams.get("refresh") === "1";
        const payload = await fetchOfficialDailyQuota(env, bypassCache);
        return Response.json(payload, {
          status: payload.ok ? 200 : 502,
          headers: { "Cache-Control": "no-store" },
        });
      } catch (err) {
        const message = err instanceof Error ? err.message : String(err);
        return Response.json(
          { ok: false, configured: true, error: message },
          { status: 502, headers: { "Cache-Control": "no-store" } },
        );
      }
    }

    if (segments.length >= 2 && (segments[0] === "pub" || segments[0] === "sub")) {
      const roomId = segments[1];
      if (roomId.length === 0 || roomId.length > MAX_ROOM_ID_LEN || !ROOM_ID_PATTERN.test(roomId)) {
        return new Response("Invalid roomId (use 1-64 alphanumeric, '-', or '_' chars)", { status: 400 });
      }

      const id = env.ROOMS.idFromName(roomId);
      const stub = env.ROOMS.get(id);
      return stub.fetch(request);
    }

    return new Response("Not Found", { status: 404 });
  },
};
```

</details>

创建完成后，在 `pulsar-relay` 文件夹打开 PowerShell 执行：

```powershell
npm.cmd install
# 如果需要代理请取消下面这行注释并改成你的代理端口：
# $env:HTTPS_PROXY = "http://127.0.0.1:7890"
npx.cmd wrangler login
npx.cmd wrangler deploy
```

### 部署完成后如何验证与使用

1. 部署成功时命令行会打印你的专属 Worker 域名，例如：
   `https://pulsar-music.your-subdomain.workers.dev`
2. 用浏览器访问该地址，若看到如下 JSON 即代表部署成功：
   ```json
   { "ok": true, "service": "pulsar-live-relay", "protocolVersion": 1, ... }
   ```
3. **（强烈推荐）设置推流密码，防止陌生人白嫖额度**：
   ```powershell
   npx.cmd wrangler secret put RELAY_TOKEN
   ```
   输入一个自定义密码即可。设置后，只有填写了相同密码的播主才能推流（以及查询 `/quota` 额度）；**听众收听无需填密码**。
4. **（可选）开启插件内「Cloudflare 今日官方额度」显示**：
   配置后，插件 **「播歌」** 页会自动显示当天（每天北京时间 08:00 / UTC 00:00 重置）的 **DO 活跃时长（GB-s 与剩余小时）**、**DO 请求数** 与 **Worker 请求数**，所有使用该中继的播主均可直接查看，且 API Token 仅保存在你自己的中继服务端、绝不暴露给客户端：
   1. 获取 **Account ID**：登录 [Cloudflare 控制台](https://dash.cloudflare.com/)，查看浏览器地址栏 `https://dash.cloudflare.com/<这里32位字母数字就是AccountID>/...`（或进入 **Workers & Pages** 右侧边栏复制 **Account ID**）；
   2. 创建**最小权限只读 API Token**：点击右上角头像 → **My Profile（我的个人资料）** → **API Tokens（API 令牌）** → **Create Token（创建令牌）** → 选择最下方 **Create Custom Token（创建自定义令牌）**；
      * Token name 随便填（如 `pulsar-quota-read`）；
      * **Permissions（权限）** 只添加一条：`Account（账户）` → `Account Analytics（账户分析）` → `Read（读取）`；
      * 点击 **Continue to summary** → **Create Token**，复制生成的令牌；
   3. 在 `Pulsar.Relay.CfWorker`（或你的 `pulsar-relay`）目录执行以下两条命令写入 Secret：
      ```powershell
      npx.cmd wrangler secret put CF_ACCOUNT_ID
      npx.cmd wrangler secret put CF_API_TOKEN
      ```
   4. 验证：浏览器访问 `https://<你的子域名>.workers.dev/quota`（若设置了 `RELAY_TOKEN`，则访问 `.../quota?token=你的密码`），看到 `"configured": true` 和 `doDurationGbSeconds` 即配置成功。
5. 打开游戏内 `/pulsar` → **「播歌」** → 选择音源 **「实时内录（QQ 音乐 / 网易云 / Apple Music / 波点 / 任意进程）」**：
   * 在中继地址栏填入：`wss://pulsar-music.your-subdomain.workers.dev`
   * 若设置了 `RELAY_TOKEN`，在下一栏填入密码
   * 点击 **「应用配置」** 并开启播歌，打开音乐软件播放即可！（音乐暂停超过 3 秒后插件会自动进入**静音休眠**，停止上传以节省代理流量和 Cloudflare 时长额度，恢复播放即刻秒醒。）

### 常见问题排查

* **PowerShell 报错“无法加载文件 npm.ps1，因为在此系统上禁止运行脚本”**：把命令里的 `npm` / `npx` 换成 `npm.cmd` / `npx.cmd` 即可。
* **QQ 音乐 / 网易云内录没有声音**：请确保音乐软件里**关闭了“独占模式 / WASAPI 独占”**（使用普通共享输出），Windows 进程内录要求音频经过系统混音器。
* **播主或听众连接中继失败 / 一直重连**：在 `/pulsar` → **「设置」** → **「实时流网络代理」** 中选择「跟随系统代理」或填入你的 HTTP/SOCKS5 代理，点击 **「测试连通性」** 验证。

---

## 原版归属与开源协议

* 本项目基于 [Drovolon/Pulsar](https://github.com/Drovolon/Pulsar) 二次开发，遵循原项目 **AGPL-3.0-or-later** 开源协议。
* 原版技术文档：[DESIGN.md](./DESIGN.md) | [CONTRIBUTING.md](./CONTRIBUTING.md) | [API.md](./API.md)
