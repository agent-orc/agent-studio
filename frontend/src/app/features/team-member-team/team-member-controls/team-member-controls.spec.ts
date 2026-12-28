import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { TeamMemberEntry } from '../team-member-team-view/team-member-team.model';
import { TeamMemberControlsComponent } from './team-member-controls';

@Component({ standalone: true, imports: [TeamMemberControlsComponent], changeDetection: ChangeDetectionStrategy.OnPush,
  // eslint-disable-next-line @angular-eslint/component-max-inline-declarations -- The host exists only in this spec.
  template: `
  <ng-template #verification><span class="verification"></span></ng-template>
  <app-team-member-controls [person]="person()" workspaceId="team" [error]="error()" [verification]="verification" />` })
class HostComponent {
  readonly person = input.required<TeamMemberEntry>();
  readonly error = input('');
}

const member = (state: string, kind: 'workspace' | 'project') => ({ id: 'quinn', source: 'catalogue',
  activation: { teamMemberId: 'quinn', roleId: 'cost-controller', state, place: { kind, id: 'one' } } }) as unknown as TeamMemberEntry;

describe('TeamMemberControlsComponent', () => {
  function render(person: TeamMemberEntry, error = '') {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(HostComponent);
    fixture.componentRef.setInput('person', person);
    fixture.componentRef.setInput('error', error);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    return { fixture, root, http: TestBed.inject(HttpTestingController),
      buttons: () => [...root.querySelectorAll('button')].map(button => button.textContent?.trim()),
      line: () => root.querySelector('[data-testid="team-member-run-line"]')?.textContent?.trim() };
  }

  it('leaves Ask and Retire to an inactive member of a workspace and replaces its latest run', () => {
    const { fixture, http, buttons, line } = render(member('active', 'workspace'));
    http.expectOne('/api/workspaces/team/team-members/quinn/latest-run').flush({ refusal: null, run: { state: 'waiting',
      plannedAtUtc: '2026-12-28T09:00:00Z', reasonText: 'The permission of this member has ended.' } });
    fixture.detectChanges();
    expect(buttons()).toEqual(['Ask', 'Run now', 'Pause', 'Deactivate', 'Retire']);
    expect(line()).toBe('Waits: The permission of this member has ended.');
    fixture.componentRef.setInput('person', member('inactive', 'workspace'));
    fixture.detectChanges();
    expect(buttons()).toEqual(['Ask', 'Retire']);
    expect(line()).toBe('Does not run while deactivated.');
    http.verify();
  });

  it('keeps Reactivate with its verification for an inactive member of a project', () => {
    const { root, buttons, line, http } = render(member('inactive', 'project'));
    expect(buttons()).toEqual(['Ask', 'Reactivate', 'Retire']);
    expect(root.querySelector('.verification')).not.toBeNull();
    expect(line()).toBe('Does not run while deactivated.');
    http.verify();
  });

  it('offers Resume and Deactivate to a paused member', () => {
    expect(render(member('paused', 'workspace')).buttons()).toEqual(['Ask', 'Run now', 'Resume', 'Deactivate', 'Retire']);
  });

  it('shows an error directly below the buttons', () => {
    const { root } = render(member('active', 'workspace'), 'Pause failed. Try again.');
    const alert = root.querySelector('.member-actions')!.nextElementSibling!;
    expect([alert.getAttribute('role'), alert.textContent]).toEqual(['alert', 'Pause failed. Try again.']);
  });
});
