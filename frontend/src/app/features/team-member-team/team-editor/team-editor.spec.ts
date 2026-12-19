import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { TeamDefinition, TeamEditorMember, TeamEditorState, TeamIssue, TeamRelation } from '../team-editor.model';
import { TeamEditorComponent } from './team-editor';

const scope = { workspaceId: 'ws' };
const endpoint = '/api/workspaces/ws/team';
const kinds = ['design.rule.change', 'design.review.ui'];
const design: TeamEditorMember = {
  id: 'prs_design', name: 'Sasha Reed', handle: '@sasha', roleId: 'design-lead', role: 'Design lead',
  revision: '2026.12.7', state: 'active', place: null, previousHandles: [], grantable: kinds,
};
const quality: TeamEditorMember = {
  ...design, id: 'prs_quality', name: 'Quinn', handle: '@quinn', roleId: 'quality-lead', role: 'Quality lead', grantable: [],
};
const designWarning: TeamIssue = {
  severity: 'warning', code: 'design-rights-missing',
  message: 'Add design decision rights for prs_design.', memberIds: [design.id],
};
const opinion: TeamRelation = { kind: 'second-opinion-for', from: quality.id, to: design.id };
const dispute: TeamRelation = { ...opinion, kind: 'decides-disputes-of' };

function mount(members: TeamEditorMember[], relations: TeamRelation[] = []) {
  TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
  const fixture = TestBed.createComponent(TeamEditorComponent);
  const http = TestBed.inject(HttpTestingController);
  const definition: TeamDefinition = { schemaVersion: 1, members: members.map(member => member.id), relations, rights: [] };
  const state: TeamEditorState = {
    scope, version: 'active-version', owner: 'Morgan', definition, members, roles: [], workspaceMembers: [],
    operations: kinds.map(id => ({ id, title: id, ownerOnly: false })),
  };
  fixture.componentRef.setInput('scope', scope);
  fixture.componentRef.setInput('scopeLabel', 'Workspace');
  fixture.detectChanges();
  http.expectOne({ method: 'POST', url: endpoint + '/load' }).flush(state);
  fixture.detectChanges();
  http.expectOne({ method: 'GET', url: '/api/versions/history/team/ws' }).flush({ entries: [] });
  fixture.detectChanges();
  const root: HTMLElement = fixture.nativeElement;
  const action = () => root.querySelector<HTMLButtonElement>('[data-testid="add-design-rights"]');
  const check = () => {
    [...root.querySelectorAll('button')].find(button => button.textContent?.trim() === 'Check')!.click();
    fixture.detectChanges();
    return http.expectOne({ method: 'POST', url: endpoint + '/check' });
  };
  return { fixture, http, root, action, check };
}

describe('TeamEditorComponent design rights', () => {
  beforeEach(() => {
    vi.stubGlobal('matchMedia', () => ({ matches: false }));
    vi.stubGlobal('ResizeObserver', class {
      observe = vi.fn();
      disconnect = vi.fn();
    });
  });
  afterEach(() => vi.unstubAllGlobals());

  it('keeps the warning action on the same row when a fresh check reorders issues', () => {
    const { fixture, http, action, check } = mount([design, quality]);
    const otherWarning: TeamIssue = {
      severity: 'warning', code: 'missing-second-opinion', message: 'An unrelated warning.', memberIds: [quality.id],
    };
    check().flush({ issues: [otherWarning, designWarning] });
    fixture.detectChanges();
    const button = action();
    expect(button).toBeTruthy();

    check().flush({ issues: [{ ...designWarning }, { ...otherWarning }, { ...otherWarning }] });
    fixture.detectChanges();
    expect(action()).toBe(button);
    http.verify();
  });

  it.each([
    { name: 'adds the Quality relation', members: [design, quality], relations: [], expected: [opinion] },
    { name: 'keeps one copy of the Quality relation', members: [design, quality], relations: [opinion], expected: [opinion] },
    { name: 'preserves a conflicting dispute relation', members: [design, quality], relations: [dispute], expected: [dispute] },
    { name: 'works without a Quality lead', members: [design], relations: [], expected: [] },
  ])('$name in the checked draft', ({ members, relations, expected }) => {
    const { fixture, http, root, action, check } = mount(members, relations);
    check().flush({ issues: [designWarning] });
    fixture.detectChanges();
    action()!.click();
    fixture.detectChanges();
    expect(action()).toBeNull();
    expect(root.textContent).toContain('Unpublished draft');
    http.expectNone(() => true);

    const request = check();
    expect(request.request.body).toEqual({
      schemaVersion: 1, members: members.map(member => member.id), relations: expected,
      rights: kinds.map(decisionKind => ({ decisionKind, right: 'alone', holder: design.handle, team: scope })),
    });
    request.flush({ issues: [] });
    http.verify();
  });

  it('explains the required role and autonomy when the member cannot hold both rights', () => {
    const { fixture, http, root, action, check } = mount([{ ...design, grantable: kinds.slice(0, 1) }]);
    check().flush({ issues: [designWarning] });
    fixture.detectChanges();
    expect(action()).toBeNull();
    expect(root.textContent).toContain('a role revision that supports both rights and autonomy A1 or higher');
    http.verify();
  });
});
