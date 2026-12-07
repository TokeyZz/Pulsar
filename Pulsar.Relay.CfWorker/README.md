# Pulsar(EXTRA) 免费音频中继（Cloudflare Workers + Durable Objects）

极简 WebSocket Opus 音频帧中继服务，已针对 Cloudflare **Workers Free 免费套餐**配置好 `new_sqlite_classes` 与 WebSocket Hibernation API（无人播歌零消耗，单房间可带 50~100+ 听众）。

## 快速部署步骤

1. 注册 [Cloudflare 账号](https://dash.cloudflare.com/) 并安装 [Node.js](https://nodejs.org/)；
2. 在本目录打开 PowerShell 执行：

```powershell
cd Pulsar.Relay.CfWorker
npm.cmd install

# （可选）国内命令行若连不上 Cloudflare，先设置本地代理端口（如 Clash 7890 / v2rayN 10809）：
# $env:HTTPS_PROXY = "http://127.0.0.1:7890"

npx.cmd wrangler login
npx.cmd wrangler deploy
```

3. 部署成功后，浏览器访问输出的 `https://<你的子域名>.workers.dev`，看到 `{"ok":true,"service":"pulsar-live-relay",...}` 即成功。
4. 在 Pulsar(EXTRA) 插件 **「播歌 → 实时内录」** 中填入你的 Worker 地址，例如：
   `wss://your-worker.workers.dev`

## 可选：开启推流密码（防止陌生人白嫖额度）

```powershell
npx.cmd wrangler secret put RELAY_TOKEN
```

设置后，只有填写了相同 Token 的播主才能推流（以及查询 `/quota`）；**听众拉流无需 Token**。

## 可选：开启插件内 Cloudflare 官方今日额度显示（`GET /quota`）

1. 在 [Cloudflare 控制台](https://dash.cloudflare.com/) 获取 32 位 **Account ID**（地址栏 `dash.cloudflare.com/<AccountID>/...`）；
2. 在 **My Profile → API Tokens → Create Custom Token** 创建一个**仅勾选 `Account → Account Analytics → Read`** 的最小权限只读令牌；
3. 执行以下命令写入中继 Secret（Token 仅留在服务端，不会暴露给客户端）：

```powershell
npx.cmd wrangler secret put CF_ACCOUNT_ID
npx.cmd wrangler secret put CF_API_TOKEN
```

配置后访问 `https://<你的子域名>.workers.dev/quota`（如设了 `RELAY_TOKEN` 则加 `?token=你的密码`）返回 `"configured": true` 即生效，插件「播歌」页会自动显示今日官方真实用量与剩余小时。

> 完整图文教程与单文件复制源码详见仓库根目录 [README.md](../README.md)。
