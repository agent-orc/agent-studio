#!/usr/bin/env node
// Measures how fast the pages of a running Studio are in the browser (AGT-5639).
// The backend starts it after a deploy: backend/Features/Diagnostics/PageSpeed/.
//
// PAGE_SPEED_PLAN    { baseUrl, pages: [{ id, route, width }], session: { name, value } | null }
// PAGE_SPEED_OUTPUT  file for [{ id, runs: [values], error }]
//
// Every page is opened twice, one after the other, each time in a fresh browser context.
// Only GET requests leave the browser.
import { createRequire } from 'node:module';
import { writeFile } from 'node:fs/promises';

const RUNS = 2;
const IDLE_MS = 10_000;
const LOAD_LIMIT_MS = 45_000;
const QUIET_MS = 1_000;
const QUIET_LIMIT_MS = 10_000;
const HUB = '/hubs/v1/studio';

const { chromium } = createRequire(new URL('../frontend/package.json', import.meta.url))('playwright-core');
const plan = JSON.parse(process.env.PAGE_SPEED_PLAN);
const base = new URL(plan.baseUrl);
const sleep = ms => new Promise(done => setTimeout(done, ms));

/**
 * Runs in the page before its own scripts. It notes when the main region shows text without a
 * loading surface. The live connection usually negotiates with a POST; the capture answers that
 * itself, and the socket then opens without the made-up connection id, which the hub accepts.
 */
function instrument(hub) {
  const Native = window.WebSocket;
  window.WebSocket = class extends Native {
    constructor(url, protocols) {
      const target = new URL(url, window.location.href);
      if (target.pathname === hub) target.searchParams.delete('id');
      super(target.href, protocols);
    }
  };
  const samples = [];
  const timer = setInterval(() => {
    const region = document.querySelector('#studio-main, [data-testid="mobile-scroll"]');
    const loading = !region || region.querySelector('[data-testid^="loading-surface-"], p[aria-busy="true"]');
    samples.push([performance.now(), loading ? 0 : region.textContent.trim().length]);
  }, 100);
  window.__pageSpeed = {
    ready: () => (samples.at(-1)?.[1] ?? 0) > 0,
    /** The start of the last stretch with at least 80 % of the text that the loaded page shows. */
    stop: () => {
      clearInterval(timer);
      const enough = (samples.at(-1)?.[1] ?? 0) * 0.8;
      let first = samples.length - 1;
      while (first > 0 && samples[first - 1][1] >= enough) first -= 1;
      return enough > 0 ? samples[first][0] : null;
    },
  };
}

async function measure(browser, { route, width }) {
  const context = await browser.newContext({
    viewport: { width, height: width < 768 ? 844 : 900 }, deviceScaleFactor: 1, serviceWorkers: 'block',
  });
  try {
    if (plan.session) {
      await context.addCookies([{ ...plan.session, url: base.origin, secure: true, httpOnly: true, sameSite: 'Lax' }]);
    }
    await context.addInitScript(instrument, HUB);
    const page = await context.newPage();
    const cdp = await context.newCDPSession(page);
    const answers = new Map();
    const open = new Set();
    let requests = 0;
    let lastTraffic = Date.now();

    // Fetch pauses every request before it leaves. Playwright's own routing would switch the HTTP cache off.
    cdp.on('Fetch.requestPaused', ({ requestId, request }) => {
      const url = new URL(request.url);
      const answer = request.method === 'GET' ? cdp.send('Fetch.continueRequest', { requestId })
        : request.method === 'POST' && url.origin === base.origin && url.pathname === `${HUB}/negotiate`
          ? cdp.send('Fetch.fulfillRequest', {
            requestId, responseCode: 200, responseHeaders: [{ name: 'Content-Type', value: 'application/json' }],
            body: Buffer.from(JSON.stringify({
              negotiateVersion: 1, connectionId: 'page-speed', connectionToken: 'page-speed',
              availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
            })).toString('base64'),
          })
          : cdp.send('Fetch.failRequest', { requestId, errorReason: 'BlockedByClient' });
      // The page can cancel a paused request, for example when it changes the view.
      answer.catch(() => undefined);
    });
    cdp.on('Network.requestWillBeSent', ({ requestId, request }) => {
      if (request.method !== 'GET' || !request.url.startsWith('http')) return;
      requests += 1;
      lastTraffic = Date.now();
      open.add(requestId);
      answers.set(requestId, { path: new URL(request.url).pathname, bytes: answers.get(requestId)?.bytes ?? 0 });
    });
    cdp.on('Network.dataReceived', ({ requestId, dataLength }) => {
      const answer = answers.get(requestId);
      if (answer) answer.bytes += dataLength;
    });
    const settle = ({ requestId }) => { if (open.delete(requestId)) lastTraffic = Date.now(); };
    cdp.on('Network.loadingFinished', settle);
    cdp.on('Network.loadingFailed', settle);
    await cdp.send('Network.enable');
    await cdp.send('Performance.enable');
    await cdp.send('Fetch.enable', { patterns: [{ urlPattern: '*', requestStage: 'Request' }] });
    const metric = async name => (await cdp.send('Performance.getMetrics')).metrics.find(item => item.name === name).value;

    const deadline = Date.now() + LOAD_LIMIT_MS;
    const response = await page.goto(new URL(`/${route}`, base).href, { waitUntil: 'commit', timeout: LOAD_LIMIT_MS });
    if (!response?.ok()) throw new Error(`Studio answered with status ${response?.status()}.`);
    try {
      await page.waitForFunction(() => window.__pageSpeed.ready(), undefined, { timeout: Math.max(1, deadline - Date.now()), polling: 200 });
    } catch {
      throw new Error(`The page was not readable after ${LOAD_LIMIT_MS / 1000} s.`);
    }
    // Text can still arrive after the first content; a page that keeps polling is taken as loaded after the limit.
    const quietLimit = Date.now() + QUIET_LIMIT_MS;
    while (Date.now() < quietLimit && (open.size > 0 || Date.now() - lastTraffic < QUIET_MS)) await sleep(100);
    const readable = await page.evaluate(() => window.__pageSpeed.stop());
    if (readable === null) throw new Error('The page went back to loading and showed no content.');

    const busyAfterLoad = await metric('TaskDuration');
    await sleep(IDLE_MS);
    const busyAfterIdle = await metric('TaskDuration');
    const all = [...answers.values()];
    return {
      readableSeconds: readable / 1000,
      loadMainThreadSeconds: busyAfterLoad,
      idleMainThreadSeconds: Math.max(0, busyAfterIdle - busyAfterLoad),
      heapBytes: Math.round(await metric('JSHeapUsedSize')),
      requests,
      dataBytes: all.reduce((sum, answer) => sum + answer.bytes, 0),
      largest: all.sort((a, b) => b.bytes - a.bytes).slice(0, 3),
    };
  } finally {
    await context.close();
  }
}

const browser = await chromium.launch({ headless: true });
const results = [];
try {
  for (const page of plan.pages) {
    const result = { id: page.id, runs: [], error: null };
    for (let run = 0; run < RUNS; run += 1) {
      try {
        result.runs.push(await measure(browser, page));
      } catch (error) {
        result.error = error.message.split('\n')[0].slice(0, 300);
      }
    }
    results.push(result);
  }
} finally {
  await browser.close();
}
await writeFile(process.env.PAGE_SPEED_OUTPUT, JSON.stringify(results));
