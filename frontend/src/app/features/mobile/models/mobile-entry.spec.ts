import { describe, expect, it } from 'vitest';
import type { StudioRoute } from '../../../core/navigation/studio-route';
import { parseStudioRoute } from '../../../core/navigation/studio-route';
import { PHONE_ENTRY, isPhone, pathBelow, phoneAddress, phoneEntryRoute, shortAddressRoute, type PhoneEntry } from './mobile-entry';

const START = '/m/today';
/** An address of every kind, what the table says, and the route a phone opens (null keeps the address). */
const KINDS: Record<StudioRoute['kind'], readonly [hash: string, entry: PhoneEntry, opens: string | null]> = {
  'board': ['#/projects/demo-app/board', 'phone-start', START],
  'feed': ['#/feed', 'phone-start', START],
  'decision-desk': ['#/decisions', 'phone-start', START],
  'decision-record': ['#/decisions/DEC-AGT-12', 'keep', null],
  'magazine': ['#/magazine/project%3APROJ-1/weekly/2', 'keep', null],
  'chat-history': ['#/chat-history', 'phone-start', START],
  'welcome': ['#/overview', 'phone-start', START],
  'hub': ['#/projects/demo-app/wiki?page=a.md', 'phone-start', START],
  'graph': ['#/graph', 'phone-start', START],
  'workbenches': ['#/workbenches', 'phone-start', START],
  'workbench': ['#/projects/PROJ-1/workbenches/two%20servers', 'phone-page', '/m/read/PROJ-1/two%20servers'],
  'task': ['#/tasks/AGT-1/runs', 'phone-page', '/m/card/AGT-1'],
  'workspace-settings': ['#/workspace/settings/tokens', 'phone-start', START],
  'deployment-dashboard': ['#/workspace/deployments', 'phone-start', START],
  'structure': ['#/workspace/operations/structure', 'phone-start', START],
  'progress': ['#/progress/demo-app', 'phone-start', START],
  'journal': ['#/journal/demo-app', 'phone-page', '/m/journal'],
  'team': ['#/workspace/team/qa', 'phone-start', START],
  'goal': ['#/goals/PROJ-1/AGT-G4', 'phone-page', '/m/team/goal/PROJ-1/AGT-G4'],
};
const open = (hash: string, search = '', path = '') => phoneEntryRoute({ path, search, hash });

describe('phone entry', () => {
  it.each([
    ['phone portrait', 390, 844, true], ['phone landscape', 844, 390, true],
    ['tablet', 820, 1180, false], ['desktop', 1280, 800, false],
  ] as const)('%s at %ix%i', (_name, screenWidth, screenHeight, phone) => {
    expect(isPhone({ coarsePointer: true, screenWidth, screenHeight })).toBe(phone);
    expect(isPhone({ coarsePointer: false, screenWidth, screenHeight })).toBe(false);
  });

  it.each(Object.entries(KINDS))('decides the kind %s', (kind, [hash, entry, opens]) => {
    expect(parseStudioRoute(hash)?.kind).toBe(kind);
    expect(PHONE_ENTRY[kind as StudioRoute['kind']]).toBe(entry);
    expect(open(hash)).toBe(opens);
  });

  it('opens the start page without an address and for one the Studio does not know', () => {
    for (const hash of ['', '#', '#/', '#filters=abc', '#/nonsense', '#/project/demo/feed']) expect(open(hash), hash).toBe(START);
    expect(open('', '?lang=en')).toBe(START);
    expect(open('', '', 'board')).toBe(START);
  });

  it('keeps one article, but not the list of a magazine', () => {
    expect(open('#/magazine/workspace')).toBe(START);
    expect(open('#/magazine/workspace/weekly')).toBeNull();
  });

  it('keeps a request that waits for an approval, but not the settings around it', () => {
    expect(open('#/workspace/settings/access')).toBe(START);
    for (const query of ['approval=ap-1', 'batch=b-1', 'enrollmentRequest=er-1', 'section=confirmation-levels'])
      expect(open('#/workspace/settings/access?' + query), query).toBeNull();
  });

  it('keeps sub-apps, sign-in steps, older card links and the phone view itself', () => {
    expect(open('#/apps/morning-round/start')).toBeNull();
    expect(open('#/terminal-sign-in?code=BCDFGHJK')).toBeNull();
    expect(open('', '?code=c&state=s', 'github-app/callback')).toBeNull();
    expect(open('', '?task=AGT-1')).toBeNull();
    expect(open('', '?job=slug&watchPath=x')).toBeNull();
    expect(open('#/decisions', '?decisionProject=PROJ-1&decisionReceipt=r-1')).toBeNull();
    expect(open('#/m/read')).toBeNull();
  });

  it('opens a card with and without a pane, and links to it inside the phone view', () => {
    for (const hash of ['#/tasks/AGT-1', '#/tasks/AGT-1/runs', '#/tasks/AGT-1?view=log']) {
      expect(open(hash), hash).toBe('/m/card/AGT-1');
      expect(phoneAddress(hash), hash).toBe('#/m/card/AGT-1');
    }
    expect(phoneAddress('#/decisions')).toBe('#/decisions');
  });

  it('reads the short address below the base path', () => {
    expect(shortAddressRoute(pathBelow('/m', '/'))).toEqual({ page: 'today', subPath: [] });
    expect(shortAddressRoute(pathBelow('/studio/m/read', '/studio/'))).toEqual({ page: 'read', subPath: [] });
    expect(shortAddressRoute('m/unknown')).toEqual({ page: 'today', subPath: [] });
    expect(shortAddressRoute('m/read/P/a&b')).toEqual({ page: 'read', subPath: ['P', 'a&b'] });
    expect(shortAddressRoute('')).toBeNull();
    expect(shortAddressRoute('magazine')).toBeNull();
  });
});
