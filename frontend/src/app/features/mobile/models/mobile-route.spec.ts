import { describe, expect, it } from 'vitest';
import { mobileRoutePath, needsCanonicalMobilePath, isSubPath, parentRoute, parseMobileRoute } from './mobile-route';

describe('phone view route', () => {
  it('reads the page and the decoded sub-path from the hash', () => {
    expect(parseMobileRoute('#/m/decide')).toEqual({ page: 'decide', subPath: [] });
    expect(parseMobileRoute('#/m/read/Agent%20Studio/two-servers')).toEqual({ page: 'read', subPath: ['Agent Studio', 'two-servers'] });
    expect(parseMobileRoute('#/m/team&filters=abc')).toEqual({ page: 'team', subPath: [] });
    expect(parseMobileRoute('#/m/now?focus=x')).toEqual({ page: 'now', subPath: [] });
  });

  it('sends #/m and an unknown page to Today', () => {
    expect(parseMobileRoute('#/m')).toEqual({ page: 'today', subPath: [] });
    expect(parseMobileRoute('#/m/')).toEqual({ page: 'today', subPath: [] });
    expect(parseMobileRoute('#/m/board')).toEqual({ page: 'today', subPath: [] });
    expect(needsCanonicalMobilePath('#/m', parseMobileRoute('#/m')!)).toBe(true);
    expect(needsCanonicalMobilePath('#/m/today', parseMobileRoute('#/m/today')!)).toBe(false);
  });

  it('names a card only with its key', () => {
    expect(parseMobileRoute('#/m/card/AGT-1')).toEqual({ page: 'card', subPath: ['AGT-1'] });
    expect(parseMobileRoute('#/m/card')).toEqual({ page: 'today', subPath: [] });
  });

  it('leaves the desktop routes alone', () => {
    expect(parseMobileRoute('')).toBeNull();
    expect(parseMobileRoute('#/board')).toBeNull();
    expect(parseMobileRoute('#/magazine/latest')).toBeNull();
    expect(parseMobileRoute('#filters=abc')).toBeNull();
  });

  it('writes the canonical path with encoded segments', () => {
    expect(mobileRoutePath({ page: 'read', subPath: ['Agent Studio', 'a/b'] })).toBe('/m/read/Agent%20Studio/a%2Fb');
    expect(parseMobileRoute('#' + mobileRoutePath({ page: 'read', subPath: ['Agent Studio', 'a/b'] })))
      .toEqual({ page: 'read', subPath: ['Agent Studio', 'a/b'] });
  });

  it('opens all projects, one stage, one project and one stage of it, and leaves out an unknown stage', () => {
    expect(parseMobileRoute('#/m/projects/run')).toEqual({ page: 'projects', subPath: ['run'] });
    expect(parseMobileRoute('#/m/projects/board')).toEqual({ page: 'projects', subPath: [] });
    expect(parseMobileRoute('#/m/project')).toEqual({ page: 'projects', subPath: [] });
    expect(parseMobileRoute('#/m/project/PROJ-1/learn/more')).toEqual({ page: 'project', subPath: ['PROJ-1', 'learn'] });
    expect(parseMobileRoute('#/m/project/PROJ-1/board')).toEqual({ page: 'project', subPath: ['PROJ-1'] });
    expect(parentRoute({ page: 'project', subPath: ['PROJ-1', 'run'] })).toEqual({ page: 'project', subPath: ['PROJ-1'] });
    expect(parentRoute({ page: 'project', subPath: ['PROJ-1'] })).toEqual({ page: 'projects', subPath: [] });
    expect(parentRoute({ page: 'projects', subPath: [] })).toBeNull();
  });

  it('opens all servers and one server, and all of them without a name', () => {
    expect(parseMobileRoute('#/m/projects/servers/more')).toEqual({ page: 'projects', subPath: ['servers'] });
    expect(parseMobileRoute('#/m/server')).toEqual({ page: 'projects', subPath: ['servers'] });
    expect(parseMobileRoute('#/m/server/kori/more')).toEqual({ page: 'server', subPath: ['kori'] });
    expect(parentRoute({ page: 'server', subPath: ['kori'] })).toEqual({ page: 'projects', subPath: ['servers'] });
    expect(parentRoute({ page: 'projects', subPath: ['servers'] })).toBeNull();
  });

  it('names the page above a sub-page, and Today above Operations, the journal and a card', () => {
    expect(parentRoute({ page: 'read', subPath: ['p', 'd'] })).toEqual({ page: 'read', subPath: ['p'] });
    expect(parentRoute({ page: 'team', subPath: ['goal', 'p', 'k'] }, [])).toEqual({ page: 'team', subPath: [] });
    expect(parentRoute({ page: 'now', subPath: [] })).toEqual({ page: 'today', subPath: [] });
    expect(parentRoute({ page: 'listen', subPath: [] })).toEqual({ page: 'today', subPath: [] });
    expect(parentRoute({ page: 'listen', subPath: ['2026-12-28-update'] })).toEqual({ page: 'listen', subPath: [] });
    expect(parentRoute({ page: 'card', subPath: ['AGT-1'] })).toEqual({ page: 'today', subPath: [] });
    expect(parentRoute({ page: 'journal', subPath: [] })).toEqual({ page: 'today', subPath: [] });
    expect(parentRoute({ page: 'journal', subPath: ['deploy:d-1'] })).toEqual({ page: 'journal', subPath: [] });
    expect(parentRoute({ page: 'team', subPath: [] })).toBeNull();
    // A tab with its own address is no page below another one.
    expect(parentRoute({ page: 'team', subPath: ['goals'] })).toBeNull();
    expect(isSubPath({ page: 'read', subPath: ['goals'] })).toBe(true);
  });
});
