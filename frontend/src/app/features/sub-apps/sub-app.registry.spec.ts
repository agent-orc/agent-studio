import { describe, expect, it } from 'vitest';
import apps from './sub-apps.json';
import { SUB_APPS, findSubApp } from './sub-app.registry';

const DAY = /^\d{4}-\d{2}-\d{2}$/;

function isDay(value: unknown): boolean {
  return typeof value === 'string' && DAY.test(value) && new Date(`${value}T00:00:00Z`).toISOString().startsWith(value);
}

describe('SUB_APPS', () => {
  it('gives every sub-app an id of its own', () => {
    const ids = SUB_APPS.map(app => app.id);
    expect(ids).toEqual(expect.arrayContaining(['morning-round', 'look-and-voice']));
    expect(new Set(ids).size).toBe(ids.length);
    expect(ids.sort()).toEqual(Object.keys(apps).sort());
    for (const app of SUB_APPS) expect(app).toMatchObject(apps[app.id as keyof typeof apps]);
  });

  for (const app of SUB_APPS) {
    it(`has a complete manifest for ${app.id}`, async () => {
      expect(app.id).toMatch(/^[a-z][a-z0-9-]*$/);
      expect(app.name.trim()).not.toBe('');
      expect(app.owner.trim()).not.toBe('');
      expect(app.icon.length).toBeGreaterThan(0);
      for (const path of app.icon) expect(path).toMatch(/^[Mm]/);
      expect(['experiment', 'adopted']).toContain(app.state);
      expect(isDay(app.since), 'since is a day').toBe(true);
      for (const route of app.reads) expect(route, 'a GET, or a POST that only reads').toMatch(/^(?:GET \/api\/|POST \/api\/(?:operator\/attention\/detail|tasks\/reference-status|projects\/\{project\}\/morning-round\/runs\/plan|runner\/\{chat\}\/orchestrator-chat\/recipient|(?:projects\/\{project\}|workspaces\/\{workspaceId\})\/team\/(?:load|presentation\/versions))$)/);
      for (const route of app.actions) expect(route).toMatch(/^(POST|PUT|PATCH|DELETE) \/api\//);
      expect(typeof app.phone).toBe('boolean');
      expect(typeof await app.load()).toBe('function');
    });

    it(`has a review day for ${app.id} only while it is an experiment`, () => {
      if (app.state === 'experiment') {
        expect(isDay(app.reviewOn), 'reviewOn is a day').toBe(true);
        expect(app.reviewOn > app.since).toBe(true);
      } else {
        expect(app.reviewOn).toBeNull();
      }
    });
  }

  it('finds a sub-app by its id only', () => {
    expect(findSubApp('morning-round')?.name).toBe('Morning round');
    expect(findSubApp('nope')).toBeNull();
    expect(findSubApp(null)).toBeNull();
  });
});
