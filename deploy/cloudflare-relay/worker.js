// Relay between Telegram and an app hosted where Telegram is unreachable.
//   Telegram → POST /telegram/webhook → the app (APP_URL)
//   the app  → /bot<token>/<method>   → api.telegram.org (only with the X-Relay-Secret header)
// Everything else is 404, so the relay is not an open proxy.

const TELEGRAM_API = "https://api.telegram.org";
const WEBHOOK_PATH = "/telegram/webhook";

export default {
  async fetch(request, env) {
    const url = new URL(request.url);

    if (url.pathname === WEBHOOK_PATH && request.method === "POST") {
      // The app checks Telegram's secret token header itself; it is passed through unchanged.
      return forward(request, env.APP_URL.replace(/\/$/, "") + WEBHOOK_PATH, ["x-telegram-bot-api-secret-token"]);
    }

    if (url.pathname.startsWith("/bot") || url.pathname.startsWith("/file/bot")) {
      if (!env.RELAY_SECRET || !timingSafeEqual(request.headers.get("x-relay-secret") ?? "", env.RELAY_SECRET)) {
        return new Response("Not found", { status: 404 });
      }
      return forward(request, TELEGRAM_API + url.pathname + url.search, []);
    }

    return new Response("Not found", { status: 404 });
  },
};

async function forward(request, target, passHeaders) {
  const headers = new Headers();
  const contentType = request.headers.get("content-type");
  if (contentType) headers.set("content-type", contentType);
  for (const name of passHeaders) {
    const value = request.headers.get(name);
    if (value) headers.set(name, value);
  }

  const response = await fetch(target, {
    method: request.method,
    headers,
    body: request.method === "GET" || request.method === "HEAD" ? undefined : request.body,
  });
  return new Response(response.body, { status: response.status, headers: { "content-type": response.headers.get("content-type") ?? "application/json" } });
}

function timingSafeEqual(a, b) {
  const enc = new TextEncoder();
  const x = enc.encode(a);
  const y = enc.encode(b);
  if (x.length !== y.length) return false;
  let diff = 0;
  for (let i = 0; i < x.length; i++) diff |= x[i] ^ y[i];
  return diff === 0;
}
