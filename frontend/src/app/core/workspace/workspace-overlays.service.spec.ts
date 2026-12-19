import { beforeEach, describe, expect, it } from 'vitest';
import { WorkspaceOverlaysService } from './workspace-overlays.service';

describe('WorkspaceOverlaysService retired project-sources route', () => {
  beforeEach(() => {
    history.replaceState(null, '', window.location.pathname + window.location.search);
  });

  it('migrates a stale deep-link to the settings overview', () => {
    history.replaceState(null, '', '/#/workspace/settings/project-sources');
    const service = new WorkspaceOverlaysService();

    service.syncFromHash();

    expect(service.settingsOpen()).toBe(true);
    expect(service.section()).toBe('overview');
    expect(window.location.hash).toBe('#/workspace/settings');
  });
});

/**
 * Regression for the hybrid-hash collision (operator report 2026-07-21):
 * `#filters=...&/workspace/settings`. The settings deep link and the board's
 * `filters=` segment are independent hash segments (url-hash.util.ts) and must
 * coexist: opening/closing settings never disturbs the filter segment, and a
 * composite hash still opens the recognised section.
 */
describe('WorkspaceOverlaysService coexistence with a board filter segment', () => {
  const FILTERS = 'filters=projects%3AAgent%20Studio%20Marketing';

  beforeEach(() => {
    history.replaceState(null, '', window.location.pathname + window.location.search);
  });

  it('opening a section keeps an existing filters segment', () => {
    history.replaceState(null, '', `/#${FILTERS}`);
    const service = new WorkspaceOverlaysService();

    service.open('overview');

    expect(window.location.hash).toBe(`#/workspace/settings&${FILTERS}`);
  });

  it('recognises the section from a composite hash regardless of segment order', () => {
    history.replaceState(null, '', `/#${FILTERS}&/workspace/settings/task-server`);
    const service = new WorkspaceOverlaysService();

    service.syncFromHash();

    expect(service.settingsOpen()).toBe(true);
    expect(service.section()).toBe('task-server');
  });

  it('closing settings removes only its own route, leaving the filters segment', () => {
    history.replaceState(null, '', `/#/workspace/settings&${FILTERS}`);
    const service = new WorkspaceOverlaysService();
    service.syncFromHash();
    expect(service.settingsOpen()).toBe(true);

    service.close();

    expect(service.settingsOpen()).toBe(false);
    expect(window.location.hash).toBe(`#${FILTERS}`);
  });
});

describe('WorkspaceOverlaysService canonical settings routes', () => {
  beforeEach(() => {
    history.replaceState(null, '', window.location.pathname + window.location.search);
  });

  it('writes every settings section below one canonical path', () => {
    const service = new WorkspaceOverlaysService();

    service.open('tokens');
    expect(window.location.hash).toBe('#/workspace/settings/tokens');

    service.selectTokenUsagePage('codex');
    expect(window.location.hash).toBe('#/workspace/settings/tokens/codex');

    service.select('screenshots');
    expect(window.location.hash).toBe('#/workspace/settings/screenshots');

    service.select('remote-hosts');
    expect(window.location.hash).toBe('#/workspace/settings/environment');

    service.select('operations');
    expect(window.location.hash).toBe('#/workspace/settings/operations');
    service.close();
    expect(window.location.hash).toBe('');
  });

  it('reads legacy loose routes and republishes the canonical path', () => {
    history.replaceState(null, '', '/#/workspace/tokens/claude');
    const service = new WorkspaceOverlaysService();

    service.syncFromHash();

    expect(service.settingsOpen()).toBe(true);
    expect(service.section()).toBe('tokens');
    expect(service.tokenUsagePage()).toBe('claude');
    expect(window.location.hash).toBe('#/workspace/settings/tokens/claude');
  });

  it('opens the card token analysis page and keeps its filter segment (AGT-3267)', () => {
    history.replaceState(null, '', '/#/workspace/settings/tokens/analysis&ta=card%253DStudio%252Fjob-1');
    const service = new WorkspaceOverlaysService();

    service.syncFromHash();

    expect(service.section()).toBe('tokens');
    expect(service.tokenUsagePage()).toBe('analysis');
    expect(window.location.hash).toBe('#/workspace/settings/tokens/analysis&ta=card%253DStudio%252Fjob-1');
    service.selectTokenUsagePage('workspace');
    expect(window.location.hash).toBe('#/workspace/settings/tokens&ta=card%253DStudio%252Fjob-1');
    service.close();
    expect(window.location.hash).toBe('#ta=card%253DStudio%252Fjob-1');
  });

  it('keeps host and link targets on an Environment deep link', () => {
    history.replaceState(null, '', '/#/workspace/settings/environment?host=runner&link=tunnel');
    const service = new WorkspaceOverlaysService();
    service.syncFromHash();
    expect(service.section()).toBe('remote-hosts');
    expect(window.location.hash).toBe('#/workspace/settings/environment?host=runner&link=tunnel');
  });

  it('migrates the former remote-hosts route to Environment', () => {
    history.replaceState(null, '', '/#/workspace/settings/remote-hosts');
    const service = new WorkspaceOverlaysService();

    service.syncFromHash();

    expect(service.settingsOpen()).toBe(true);
    expect(service.section()).toBe('remote-hosts');
    expect(window.location.hash).toBe('#/workspace/settings/environment');
  });

  it('redirects the former execution-hosts route to Environment', () => {
    history.replaceState(null, '', '/#/workspace/settings/execution-hosts');
    const service = new WorkspaceOverlaysService();

    service.syncFromHash();

    expect(service.section()).toBe('remote-hosts');
    expect(window.location.hash).toBe('#/workspace/settings/environment');
  });
});

/** AGT-5022: Users, Installation and Instructions are pages; the overlay routes forward to them. */
describe('WorkspaceOverlaysService Increment 3 pages', () => {
  beforeEach(() => {
    history.replaceState(null, '', window.location.pathname + window.location.search);
  });

  it.each([
    ['/workspace/settings/access', 'access', '#/users'],
    ['/workspace/settings/access?approval=apr_1', 'access', '#/users?approval=apr_1'],
    ['/workspace/settings/first-run', 'first-run', '#/installation/setup'],
    ['/workspace/settings/prompts', 'prompts', '#/instructions'],
    ['/workspace/prompts', 'prompts', '#/instructions'],
    ['/settings', 'overview', '#/workspace/settings'],
  ] as const)('forwards the overlay route %s to its page', (route, section, page) => {
    history.replaceState(null, '', `/#${route}`);
    const service = new WorkspaceOverlaysService();

    service.syncFromHash();

    expect(service.settingsOpen()).toBe(true);
    expect(service.section()).toBe(section);
    expect(window.location.hash).toBe(page);
  });

  it.each([
    ['/users', 'access'],
    ['/installation', 'installation'],
    ['/installation/setup', 'first-run'],
    ['/instructions', 'prompts'],
  ] as const)('opens the page route %s in place', (route, section) => {
    history.replaceState(null, '', `/#${route}`);
    const service = new WorkspaceOverlaysService();

    service.syncFromHash();

    expect(service.section()).toBe(section);
    expect(window.location.hash).toBe(`#${route}`);
  });

  it('writes the page routes when a section opens', () => {
    const service = new WorkspaceOverlaysService();

    service.open('access');
    expect(window.location.hash).toBe('#/users');
    service.select('installation');
    expect(window.location.hash).toBe('#/installation');
    service.select('first-run');
    expect(window.location.hash).toBe('#/installation/setup');
    service.select('prompts');
    expect(window.location.hash).toBe('#/instructions');
    service.select('caps');
    expect(window.location.hash).toBe('#/workspace/settings/caps');
  });

  it('keeps the picked project of the Instructions page in its route', () => {
    const service = new WorkspaceOverlaysService();

    service.openInstructions('agent-studio');
    expect(window.location.hash).toBe('#/instructions?project=agent-studio');
    expect(service.instructionsProject()).toBe('agent-studio');

    service.openInstructions(null);
    expect(window.location.hash).toBe('#/instructions');

    history.replaceState(null, '', '/#/workspace/settings/prompts?project=docs');
    service.syncFromHash();
    expect(service.instructionsProject()).toBe('docs');
    expect(window.location.hash).toBe('#/instructions?project=docs');
  });
});
