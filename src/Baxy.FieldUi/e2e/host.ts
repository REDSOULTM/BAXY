import { chromium, type Browser, type Page, type WebSocketRoute } from '@playwright/test';
import { createServer, type ViteDevServer } from 'vite';
import { fileURLToPath } from 'node:url';

/* A stand-in for Baxy.App, for the view's logic without the real app: Vite serves the view's own sources, a headless
   browser opens it (Edge by default; BAXY_TEST_BROWSER names another executable), and the host's routes and its
   `/events` socket are answered here. Nothing opens a window and nothing leaves the PC. */

const ROOT = fileURLToPath(new URL('..', import.meta.url));
const ROUTES = /^\/(turn|confirmation|accessibility|settings|proposals|metrics|triggers|routines|ring|surfaces|sessions|voice|power|memory|kept|catalog|agent|update|profile|engine)(\/|$)/;

export interface Call { method: string; path: string; body: unknown }
export interface Reply { status?: number; body?: unknown }

export interface Host {
  page: Page;
  /** every call the view made to the host's routes, in order. */
  calls: Call[];
  /** sends one host event over `/events`. */
  emit: (ev: Record<string, unknown>) => void;
  /** the reply to a route: a JSON body, or a status for a refusal; default {}. It may take its time (a promise). */
  reply: (path: string, fn: (c: Call) => Reply | Promise<Reply>) => void;
  /** the `/events` socket falls, as when the host's end closes; a socket that connects again gets the state so far. */
  drop: () => void;
  close: () => Promise<void>;
}

let server: ViteDevServer | null = null;
let browser: Browser | null = null;

async function base(): Promise<string> {
  if (!server) {
    server = await createServer({ root: ROOT, configFile: `${ROOT}/vite.config.ts`, logLevel: 'silent', server: { host: '127.0.0.1', port: 0, hmr: false } });
    await server.listen();
  }
  return server.resolvedUrls!.local[0];
}

export async function stopHost(): Promise<void> {
  await browser?.close(); browser = null;
  await server?.close(); server = null;
}

/** opens the view against a host that is up, powered and idle with the given transcript. The microphone mode is `off`
 *  unless `mic` says another; `fresh` is a profile that never chose one (no `baxy.mic` stored: the first launch). */
export async function openView(opts: { items?: unknown[]; mic?: string; fresh?: boolean } = {}): Promise<Host> {
  const url = await base();
  browser ??= process.env.BAXY_TEST_BROWSER
    ? await chromium.launch({ executablePath: process.env.BAXY_TEST_BROWSER })
    : await chromium.launch({ channel: 'msedge' });
  const ctx = await browser.newContext({ viewport: { width: 1400, height: 860 } });
  const page = await ctx.newPage();
  const calls: Call[] = [];
  const replies = new Map<string, (c: Call) => Reply | Promise<Reply>>();
  let socket: WebSocketRoute | null = null;
  // like the host, a socket that connects gets the state so far (StrictMode connects twice)
  const history: string[] = [];
  const emit = (ev: Record<string, unknown>) => { const m = JSON.stringify(ev); history.push(m); socket?.send(m); };

  await page.route((u) => ROUTES.test(u.pathname), async (route) => {
    const req = route.request();
    const path = new URL(req.url()).pathname;
    let body: unknown;
    try { body = req.postDataJSON(); } catch { body = req.postData(); }
    const call = { method: req.method(), path, body };
    calls.push(call);
    const r = (await replies.get(path)?.(call)) ?? {};
    await route.fulfill({ status: r.status ?? 200, contentType: 'application/json', body: JSON.stringify(r.body ?? {}) });
  });
  await page.routeWebSocket(/\/events$/, (ws) => {
    socket = ws;
    for (const m of history) ws.send(m);
  });
  // the specs read the view's Spanish words: the host's language is Spanish (and so is the first paint's cache) whatever
  // Windows' language is; a spec that answers /settings/general itself keeps the cache's Spanish
  replies.set('/settings/general', () => ({ body: { language: 'es', languageInUse: 'es' } }));
  await page.addInitScript((mic) => {
    try { localStorage.setItem('bx-avatar', 'live'); localStorage.setItem('baxy.lang', 'es'); if (mic) localStorage.setItem('baxy.mic', mic); } catch { /* none */ }
  }, opts.fresh ? '' : opts.mic ?? 'off');

  emit({ type: 'agent', built: true, ready: true, powered: true });
  emit({ type: 'boot', stt: true, wake: true, tts: true, model: true, startedAt: 1, readyAt: 2 });
  emit({ type: 'voice', available: true, mode: 'off', speaking: false });
  emit({ type: 'state', value: 'idle' });
  emit({ type: 'transcript', items: opts.items ?? [] });
  await page.goto(url);
  await page.waitForSelector('.bx-statel');
  return {
    page, calls, emit,
    reply: (path, fn) => { replies.set(path, fn); },
    drop: () => { const ws = socket; socket = null; void ws?.close(); },
    close: () => ctx.close(),
  };
}

/** a card waiting for the person's Sí or No. */
export function card(id: string, over: Record<string, unknown> = {}) {
  return { who: 'card', id, ts: '12:00', kind: 'confirm', title: 'Borrar notas.txt', target: 'Escritorio', expires: Date.now() + 120_000, status: 'pending', ...over };
}
