import type { Page } from '@playwright/test';

interface ForwardedTurn {
  ok: boolean;
  replyId: string | null;
  error: string | null;
}

const TURNS_ROUTE = /\/api\/runner\/.+\/orchestrator-chat\/turns(?:\/[^/?]+\/(?:events|stop))?(?:\?.*)?$/;

/**
 * Since CH-3 the side sheet sends through the streamed turns route
 * (`POST .../orchestrator-chat/turns`, then the turn's events). Mocked specs
 * keep stubbing the synchronous `POST .../orchestrator-chat` as their reply
 * source: this bridge accepts the turn with 202, forwards the unchanged body
 * through the page to that stub (so `waitForRequest` on it still sees the
 * send), and replays the stub's outcome as a finished or failed turn. The
 * side sheet then reads the stored reply back from the stubbed history.
 *
 * Install it after the spec's own catch-all routes: Playwright asks the most
 * recently registered route first.
 */
export async function installStreamedTurnBridge(page: Page): Promise<void> {
  const outcomes = new Map<string, Promise<ForwardedTurn>>();
  let sequence = 0;

  await page.route(TURNS_ROUTE, async route => {
    const request = route.request();
    const pathname = new URL(request.url()).pathname;
    const match = /^(\/api\/runner\/(.+)\/orchestrator-chat)\/turns(?:\/([^/]+)\/(events|stop))?$/.exec(pathname);
    if (!match) {
      await route.fallback();
      return;
    }
    const [, chatPath, encodedContext, turnId, action] = match;
    const contextKey = decodeURIComponent(encodedContext);

    if (!turnId) {
      const id = `e2e-turn-${++sequence}`;
      outcomes.set(id, page.evaluate(async ({ path, body }) => {
        const response = await fetch(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body });
        const json = await response.json().catch(() => null) as
          { reply?: { id?: string; errorMessage?: string | null }; error?: string } | null;
        return {
          ok: response.ok,
          replyId: json?.reply?.id ?? null,
          error: response.ok ? null : (json?.error ?? `HTTP ${response.status}`),
        };
      }, { path: chatPath, body: request.postData() ?? '{}' }));
      await route.fulfill({ status: 202, json: { contextKey, turnId: id, status: 'running' } });
      return;
    }

    const outcome = await outcomes.get(turnId);
    if (!outcome) {
      await route.fulfill({ status: 404, json: { error: 'Unknown chat turn.' } });
      return;
    }
    const status = outcome.ok ? 'completed' : 'failed';
    if (action === 'stop') {
      await route.fulfill({ json: { contextKey, turnId, status } });
      return;
    }
    const after = Number(new URL(request.url()).searchParams.get('after') ?? '0');
    const terminal = {
      type: outcome.ok ? 'turn.finished' : 'turn.failed',
      contextKey,
      turnId,
      seq: 1,
      at: new Date().toISOString(),
      label: outcome.ok ? 'Answer ready' : 'Turn failed',
      status,
      replyTurnId: outcome.replyId,
      error: outcome.error,
    };
    await route.fulfill({
      json: { contextKey, turnId, status, lastSeq: 1, droppedEvents: 0, events: after >= 1 ? [] : [terminal] },
    });
  });
}
