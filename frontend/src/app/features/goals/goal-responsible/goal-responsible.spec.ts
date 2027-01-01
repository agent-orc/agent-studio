import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import type { GoalResponsible } from '../../../models/project-goals.model';
import { AuthService } from '../../../services/auth.service';
import { GoalResponsibleComponent } from './goal-responsible';

describe('GoalResponsibleComponent', () => {
  const quinn: GoalResponsible = { handle: '@quinn', name: 'Quinn', role: 'quality-lead', filled: true, instanceId: 'prs_quinn' };

  async function render(responsible: GoalResponsible, inputs: { showRole?: boolean; projectId?: string } = {}) {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: AuthService, useValue: { status: signal({ user: { role: 'owner' } }) } }] });
    const fixture = TestBed.createComponent(GoalResponsibleComponent);
    fixture.componentRef.setInput('responsible', responsible);
    fixture.componentRef.setInput('goalKey', 'MEMO-G10');
    for (const [name, value] of Object.entries(inputs)) fixture.componentRef.setInput(name, value);
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    return { fixture, host, find: (id: string) => host.querySelector(`[data-testid="${id}"]`) };
  }

  it('shows the avatar and name, and the role only when asked', async () => {
    const { fixture, host, find } = await render(quinn, { projectId: 'PROJ-002' });
    expect(find('participant-avatar')).not.toBeNull();
    expect(find('goal-responsible-name')!.textContent).toBe('Quinn');
    expect(host.textContent).not.toContain('Quality lead');
    expect(find('goal-choose')).toBeNull();
    fixture.componentRef.setInput('showRole', true);
    await fixture.whenStable();
    expect(host.textContent).toContain('Quality lead');
  });

  it('shows the Owner without a role', async () => {
    const { host, find } = await render({ handle: 'owner', name: 'Owner', filled: true }, { showRole: true });
    expect(find('goal-responsible-name')!.textContent).toBe('Owner');
    expect(host.querySelector('.responsible__role')).toBeNull();
  });

  it('warns with the role, offers Choose only with a project, and changes to the member', async () => {
    const { fixture, host, find } = await render({ role: 'quality-lead', filled: false });
    expect(find('goal-responsible-missing')!.getAttribute('data-tone')).toBe('warning');
    expect(host.textContent).toContain('Role Quality lead');
    expect(find('goal-choose')).toBeNull();
    fixture.componentRef.setInput('projectId', 'PROJ-002');
    await fixture.whenStable();
    expect(find('goal-choose')).not.toBeNull();
    fixture.componentRef.setInput('responsible', quinn);
    await fixture.whenStable();
    expect(find('goal-responsible-missing')).toBeNull();
    expect(find('goal-responsible-name')!.textContent).toBe('Quinn');
  });
});
