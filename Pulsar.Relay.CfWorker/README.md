# Pulsar Live Audio Relay (Cloudflare Workers + Durable Objects)

极简 WebSocket Opus 音频帧中继服务，已针对 Cloudflare **Workers Free 免费套餐**配置好 `new_sqlite_classes` 与 WebSocket Hibernation API。

## 部署步骤

```powershell
cd Pulsar.Relay.CfWorker
npm.cmd install

# 如果命令行需要走代理，请先执行：
# $env:HTTPS_PROXY="http://127.0.0.1:10808"

npx.cmd wrangler login
npx.cmd wrangler deploy
```

部署完成后，在 Pulsar(EXTRA) 插件「实时内录（Live Capture）」设置中填入你的 Worker 地址，例如：
`wss://your-worker.workers.dev`

## 可选：开启推流密码（防止陌生人白嫖你的中继）

```powershell
npx.cmd wrangler secret put RELAY_TOKEN
```

设置后，只有配置了相同 Token 的播主才能推流；听众拉流无需 Token。
