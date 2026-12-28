import { describe, expect, it } from 'vitest';
import { mobileRoutePath, needsCanonicalMobilePath, parseMobileRoute } from './mobile-route';

describe('phone view route', () => {
  it('reads the page and the decoded sub-path from the hash', () => {
    expect(parseMobileRoute('#/m/decide')).toEqual({ page: 'decide', subPath: [] });
    expect(parseMobileRoute('#/m/read/Agent%20Studio/two-servers')).toEqual({ page: 'read', subPath: ['Agent Studio', 'two-servers'] });
    expect(parseMobileRoute('#/m/team&filters=abc')).toEqual({ page: 'team', subPath: [] });
    expect(parseMobileRoute('#/m/now?focus=x')).toEqual({ page: 'now', subPath: [] });
  });

  it('sends #/m and an unknown page to Decide', () => {
    expect(parseMobileRoute('#/m')).toEqual({ page: 'decide', subPath: [] });
    expect(parseMobileRoute('#/m/')).toEqual({ page: 'decide', subPath: [] });
    expect(parseMobileRoute('#/m/board')).toEqual({ page: 'decide', subPath: [] });
    expect(needsCanonicalMobilePath('#/m', parseMobileRoute('#/m')!)).toBe(true);
    expect(needsCanonicalMobilePath('#/m/decide', parseMobileRoute('#/m/decide')!)).toBe(false);
  });

  it('names a card only with its key', () => {
    expect(parseMobileRoute('#/m/card/AGT-1')).toEqual({ page: 'card', subPath: ['AGT-1'] });
    expect(parseMobileRoute('#/m/card')).toEqual({ page: 'decide', subPath: [] });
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
});
