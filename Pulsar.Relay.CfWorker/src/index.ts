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
