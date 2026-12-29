import { TestBed } from '@angular/core/testing';
import type { TaskInfo } from '../../../../models/task.model';
import { AuthSessionState, type AuthStatus } from '../../../../services/auth.service';
import { RemedyNavigationService } from '../../../../services/remedy-navigation.service';
import { RunnerAccessLinkComponent } from './runner-access-link';

describe('RunnerAccessLinkComponent', () => {
  const action = { kind: 'route', target: 'runner-access', project: 'Schulatlas', hostId: 'runner_1' };
  const held = { state: '2-ready', pickupHold: { mechanism: 'runner-project-binding', reason: 'not allowed', sinceUtc: '', unsatisfiable: true,
    resolutions: [{ kind: 'allow-runner-project', label: 'Allow Schulatlas for hosting-01-coding', detail: '', action }] } } as Partial<TaskInfo>;

  function render(task: Partial<TaskInfo>, role = 'owner') {
    const open = vi.fn();
    TestBed.configureTestingModule({ providers: [{ provide: RemedyNavigationService, useValue: { open } }] });
    TestBed.inject(AuthSessionState).status.set(
      { profile: 'networked', bootstrapRequired: false, authenticated: true, user: { role } } as AuthStatus);
    const fixture = TestBed.createComponent(RunnerAccessLinkComponent);
    fixture.componentRef.setInput('task', task);
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    return { host, open, link: host.querySelector<HTMLButtonElement>('[data-testid="runner-access-link"]') };
  }

  it('leads the Owner to the access page without opening the card', () => {
    const { host, link, open } = render(held);
    const opened = vi.fn();
    host.addEventListener('click', opened);
    expect(link!.textContent).toBe('Allow Schulatlas for hosting-01-coding');
    link!.click();
    expect(open).toHaveBeenCalledExactlyOnceWith(action);
    expect(opened).not.toHaveBeenCalled();
  });

  it.each([
    ['a person without the Owner right', held, 'operator'],
    ['a card outside Ready', { ...held, state: '3-progress' }, 'owner'],
    ['a card without this hold', { state: '2-ready', pickupHold: { ...held.pickupHold!, resolutions: [] } }, 'owner'],
  ] as const)('stays silent for %s', (_, task, role) => {
    expect(render(task as Partial<TaskInfo>, role).link).toBeNull();
  });
});
