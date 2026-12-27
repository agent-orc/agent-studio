import { describe, expect, it } from 'vitest';
import { mobileEntryRoute, mobileRoutePath, needsCanonicalMobilePath, parseMobileRoute } from './mobile-route';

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

  describe('entry rule', () => {
    const phone = { hash: '', coarsePointer: true, narrow: true, fullStudioChosen: false };

    it('sends a touch device below 768 px without a hash route to Decide', () => {
      expect(mobileEntryRoute(phone)).toBe('/m/decide');
      expect(mobileEntryRoute({ ...phone, hash: '#filters=abc' })).toBe('/m/decide');
    });

    it('keeps an address that names a route', () => {
      expect(mobileEntryRoute({ ...phone, hash: '#/board' })).toBeNull();
      expect(mobileEntryRoute({ ...phone, hash: '#/tasks/AGT-1' })).toBeNull();
    });

    it('keeps the desktop for a fine pointer, a wide screen or the full-Studio choice', () => {
      expect(mobileEntryRoute({ ...phone, coarsePointer: false })).toBeNull();
      expect(mobileEntryRoute({ ...phone, narrow: false })).toBeNull();
      expect(mobileEntryRoute({ ...phone, fullStudioChosen: true })).toBeNull();
    });
  });
});
