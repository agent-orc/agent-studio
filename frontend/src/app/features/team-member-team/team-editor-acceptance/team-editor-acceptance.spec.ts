import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { TeamDefinition, TeamEditorMember, TeamEditorState, TeamRelation, TeamRight } from '../team-editor.model';
import { TeamEditorComponent } from '../team-editor/team-editor';

const scope = { workspaceId: 'ws', projectId: 'PROJ-1' };
const endpoint = '/api/projects/PROJ-1/team';
const jordan: TeamEditorMember = {
  id: 'prs_jordan', name: 'Jordan', handle: '@jordan', roleId: 'quality-lead', role: 'Quality lead',
  revision: '1', state: 'active', place: null, previousHandles: ['@jordan-old'], grantable: ['card.acceptance'],
};
const riley: TeamEditorMember = { ...jordan, id: 'prs_riley', name: 'Riley', handle: '@riley', previousHandles: [] };
const casey: TeamEditorMember = { ...riley, id: 'prs_casey', name: 'Casey', handle: '@casey' };
const opinion: TeamRelation = { kind: 'second-opinion-for', from: riley.id, to: jordan.id };
const right: TeamRight = { decisionKind: 'card.acceptance', right: 'with-second-opinion', holder: jordan.handle, team: scope };

function mount(rights: TeamRight[], relations: TeamRelation[] = [opinion], members = [jordan, riley]) {
  TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
  const fixture = TestBed.createComponent(TeamEditorComponent);
  const http = TestBed.inject(HttpTestingController);
  const definition: TeamDefinition = { schemaVersion: 1, members: members.map(member => member.id), relations, rights };
  const state: TeamEditorState = {
    scope, version: 'v1', owner: 'Morgan', definition, members, roles: [], workspaceMembers: [],
    operations: [{ id: 'card.acceptance', title: 'Decide acceptance of a held card', ownerOnly: false }],
  };
  fixture.componentRef.setInput('scope', scope);
  fixture.componentRef.setInput('scopeLabel', 'Demo');
  fixture.detectChanges();
  http.expectOne(endpoint + '/load').flush(state);
  fixture.detectChanges();
  http.match(request => request.url.startsWith('/api/versions/')).forEach(request => request.flush({ entries: [] }));
  fixture.detectChanges();
  const root: HTMLElement = fixture.nativeElement;
  const button = (name: string) => [...root.querySelectorAll('button')].find(entry => entry.textContent?.trim() === name)!;
  const option = (name: string) => [...root.querySelectorAll('app-team-editor-acceptance label')]
    .find(entry => entry.textContent?.trim() === name)!.querySelector('input')!;
  const click = (element: HTMLElement) => { element.click(); fixture.detectChanges(); };
  const text = (id: string) => root.querySelector(`[data-testid="${id}"]`)?.textContent?.trim();
  /** Checks the draft and returns the team file the editor sends. */
  const check = () => {
    click(button('Check'));
    const request = http.expectOne(endpoint + '/check');
    request.flush({ issues: [] });
    fixture.detectChanges();
    return request.request.body as TeamDefinition;
  };
  const review = () => {
    click(button('Publish'));
    http.expectOne('/api/changes/preview').flush({ id: 'preview-1' });
    fixture.detectChanges();
  };
  return { fixture, http, root, button, option, click, text, check, review };
}

describe('card acceptance in the team editor', () => {
  beforeEach(() => {
    vi.stubGlobal('matchMedia', () => ({ matches: false }));
    vi.stubGlobal('ResizeObserver', class {
      observe = vi.fn();
      disconnect = vi.fn();
    });
  });
  afterEach(() => vi.unstubAllGlobals());

  it('shows "Advise only" for a right without a mode', () => {
    const { option, text } = mount([right]);
    expect(option('Advise only').checked).toBe(true);
    expect(option('Accept or send back when both agree').checked).toBe(false);
    expect(text('team-acceptance-effect'))
      .toBe('Jordan advises, Riley gives an independent second opinion. Every card stays with you.');
    expect(text('team-acceptance-obstacle')).toBeUndefined();
  });

  it('offers the choice only for a second-opinion right', () => {
    const { root } = mount([{ ...right, right: 'owner-only' }]);
    expect(root.querySelector('app-team-editor-acceptance')).toBeNull();
  });

  it('publishes both modes and names only the new authority before publishing', () => {
    const { fixture, http, button, option, click, text, check, review } = mount([right]);
    click(option('Accept or send back when both agree'));
    expect(text('team-acceptance-effect'))
      .toBe('Jordan decides, Riley gives an independent second opinion. If they disagree, the card stays with you.');
    expect(check().rights).toEqual([{ ...right, mode: 'act' }]);
    review();
    expect(text('team-authority-change')).toContain('Change of authority');
    expect(text('team-authority-change'))
      .toContain('Jordan and Riley can accept held cards or send them back when both agree, without asking you.');
    click(button('Publish version'));
    const publish = http.expectOne(endpoint + '/publish');
    expect(publish.request.body.definition.rights).toEqual([{ ...right, mode: 'act' }]);
    publish.flush({ version: 'v2', issues: [] });
    fixture.detectChanges();
    http.match(() => true).forEach(request => request.flush({ entries: [] }));

    click(option('Advise only'));
    expect(check().rights).toEqual([{ ...right, mode: 'shadow' }]);
    review();
    expect(text('team-authority-change')).toBeUndefined();
  });

  it('writes the kept kinds, matches them without case and drops the field with the last one', () => {
    const { option, click, check } = mount([{ ...right, ownerKeptCardKinds: ['Research', 'audit'] }]);
    expect(option('Research').checked).toBe(true);
    expect(option('audit').checked).toBe(true);
    click(option('Decision'));
    expect(check().rights[0].ownerKeptCardKinds).toEqual(['Research', 'audit', 'decision']);
    click(option('Research'));
    click(option('Decision'));
    click(option('audit'));
    expect(check().rights).toEqual([right]);
  });

  it('says that the second opinion is missing and adds it from a member who can give it', () => {
    const dispute: TeamRelation = { kind: 'decides-disputes-of', from: riley.id, to: jordan.id };
    const retired = { ...casey, id: 'prs_retired', name: 'Robin', handle: '@robin', state: 'retired' };
    const { root, button, click, text, check } = mount([{ ...right, mode: 'act' }], [dispute], [jordan, riley, casey, retired]);
    expect(text('team-acceptance-missing')).toContain('No one gives a second opinion for Jordan, so every card stays with you.');
    expect(text('team-acceptance-effect')).toBeUndefined();
    const names = [...root.querySelectorAll('[data-testid="team-acceptance-missing"] option')].map(entry => entry.textContent);
    expect(names).toEqual(['Casey']);
    click(button('Add second opinion'));
    expect(text('team-acceptance-missing')).toBeUndefined();
    expect(text('team-acceptance-effect')).toContain('Casey gives an independent second opinion');
    const draft = check();
    expect(draft.relations).toContainEqual(expect.objectContaining({ kind: 'second-opinion-for', from: casey.id, to: jordan.id }));
    expect(draft.rights).toEqual([{ ...right, mode: 'act' }]);
  });

  it('keeps both fields when another part of the team changes', () => {
    const published: TeamRight = { ...right, holder: '@jordan-old', mode: 'act', ownerKeptCardKinds: ['research'] };
    const { root, fixture, text, check, review } = mount([published]);
    const budget = root.querySelector<HTMLInputElement>('input[type="number"]')!;
    budget.value = '10';
    budget.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    const draft = check();
    expect(draft.weeklyBudgetUsd).toBe(10);
    expect(draft.rights).toEqual([published]);
    review();
    expect(text('team-authority-change')).toBeUndefined();
  });

  it.each([
    { name: 'a member is not active', rights: [{ ...right, mode: 'act' as const }], members: [jordan, { ...riley, state: 'shadow' }],
      expected: 'Riley is not active. Until then no card is judged and every card stays with you.' },
    { name: 'the right has two holders', rights: [right, { ...right, holder: riley.handle }], members: [jordan, riley],
      expected: 'This decision has more than one holder, so every card stays with you.' },
  ])('says that cards stay with the Owner when $name', ({ rights, members, expected }) => {
    expect(mount(rights, [opinion], members).text('team-acceptance-obstacle')).toBe(expected);
  });
});
