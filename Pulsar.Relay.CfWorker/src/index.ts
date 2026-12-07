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
