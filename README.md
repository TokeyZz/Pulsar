<p align="center">
  <img src="https://raw.githubusercontent.com/TokeyZz/Pulsar/main/Pulsar/images/icon.png" width="160" height="160" />
</p>

# Pulsar(EXTRA)

基于 [Drovolon/Pulsar](https://github.com/Drovolon/Pulsar) 二次开发的增强版 FFXIV Dalamud 音乐同步插件（作者：**Drovolon/采购(爆改)**），需配合 Lightless 等支持 Pulsar IPC 的同步插件使用。

> 播主和听众均需安装 Pulsar(EXTRA) 才能收听实时内录流；如果听众只装了原版 Pulsar，依然能正常兼容、不会崩溃。

---

## 对比原版 Pulsar 新增功能

1. **实时进程内录（Live Capture）**：无需下载本地音频文件，自动捕获 **QQ 音乐 / 网易云音乐 / Apple Music / 波点音乐** 或任意指定 Windows 软件的声音（使用 WASAPI Process Loopback，不会混入游戏音效或语音聊天），支持多播放器防抢麦粘性锁定与暂停自动无缝切换。
2. **低延迟 Opus 实时流**：支持 **Cloudflare Workers 免费中继** 与 **本机直连** 两种传输方式，48 kHz 立体声 Opus 编码（96~192 kbps）。
3. **实时流网络代理**：在插件 **「设置」** 页统一配置，**播主推流与听众收听双端生效**，支持跟随系统代理、自定义 HTTP / SOCKS5 代理（兼容 Clash / v2rayN / sing-box 等）及直连模式，并内置一键连通性测试。
4. **自动增益补偿（AGC）与歌名同步**：即使播主把音乐软件音量调得很低，听众端也能自动均衡到舒适响度；并通过独立进程读取 Windows SMTC 实时同步歌名与歌手。
5. **全界面简体中文与防残留强化**：支持自动 / 简体中文 / English 热切换；游戏闪退或异常强退时，后台音频进程 `Pulsar.AudioHost.exe` 具备看门狗 + 3 秒强退兜底，不占后台资源。
6. **3D 实时歌词投影（卡拉 OK 逐字高亮）**：实时内录支持 QQ 音乐（QRC 逐字）、网易云音乐（YRC 逐字）与 LRCLIB 歌词匹配与时间轴同步，经由现有中继通道同步给附近听众；支持头顶横向与身体左右两侧竖排（两侧 / 仅右侧 / 仅左侧）投影、多种配色与自定义调色、人物跑跳防抖高清渲染及暂停自动隐藏。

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
  /** Optional shared secret set via `wrangler secret put RELAY_TOKEN` to restrict who can publish. */
  RELAY_TOKEN?: string;
}

interface SocketAttachment {
  role: "pub" | "sub";
  key?: string;
}

const MAX_ROOM_ID_LEN = 64;
const ROOM_ID_PATTERN = /^[A-Za-z0-9_-]+$/;

/**
 * Stateful WebSocket audio relay room backed by SQLite Durable Objects (Free-plan compatible).
 * Uses the WebSocket Hibernation API so idle rooms consume zero duration quota.
 *
 * Routes:
 *   GET /                         -> Health JSON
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
        usage: {
          publish: "wss://<host>/pub/<roomId>?key=<optionalRoomKey>",
          subscribe: "wss://<host>/sub/<roomId>",
        },
      });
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
   输入一个自定义密码即可。设置后，只有填写了相同密码的播主才能推流；**听众收听无需填密码**。
4. 打开游戏内 `/pulsar` → **「播歌」** → 选择音源 **「实时内录（QQ 音乐 / 网易云 / 任意应用）」**：
   * 在中继地址栏填入：`wss://pulsar-music.your-subdomain.workers.dev`
   * 若设置了 `RELAY_TOKEN`，在下一栏填入密码
   * 点击 **「应用配置」** 并开启播歌，打开 QQ 音乐或网易云播放音乐即可！

### 常见问题排查

* **PowerShell 报错“无法加载文件 npm.ps1，因为在此系统上禁止运行脚本”**：把命令里的 `npm` / `npx` 换成 `npm.cmd` / `npx.cmd` 即可。
* **QQ 音乐 / 网易云内录没有声音**：请确保音乐软件里**关闭了“独占模式 / WASAPI 独占”**（使用普通共享输出），Windows 进程内录要求音频经过系统混音器。
* **播主或听众连接中继失败 / 一直重连**：在 `/pulsar` → **「设置」** → **「实时流网络代理」** 中选择「跟随系统代理」或填入你的 HTTP/SOCKS5 代理，点击 **「测试连通性」** 验证。

---

## 原版归属与开源协议

* 本项目基于 [Drovolon/Pulsar](https://github.com/Drovolon/Pulsar) 二次开发，遵循原项目 **AGPL-3.0-or-later** 开源协议。
* 原版技术文档：[DESIGN.md](./DESIGN.md) | [CONTRIBUTING.md](./CONTRIBUTING.md) | [API.md](./API.md)
