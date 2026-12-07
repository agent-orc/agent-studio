import { TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import { ArchiveRequestNoticeComponent } from './archive-request-notice.component';
import { TaskService } from '../../../../services/task.service';
import { NotificationService } from '@studio/ui/services/notification.service';
import type { TaskInfo } from '../../../../models/task.model';

/** AGT-4743: the Owner confirms an operator's archive request on the card in one click. */
describe('ArchiveRequestNoticeComponent', () => {
  const request = { requestedBy: 'service-account:sa_ops', reason: 'Owner asked to drop the abandoned delivery.',
    requestedAt: '2026-12-06T21:40:00Z', integrationStatus: 'pending' };

  function render(job: Partial<TaskInfo>, archive = vi.fn(() => of({}))) {
    TestBed.configureTestingModule({
      imports: [ArchiveRequestNoticeComponent],
      providers: [
        { provide: TaskService, useValue: { archiveWithOverride: archive } },
        { provide: NotificationService, useValue: { success: vi.fn() } },
      ],
    });
    const fixture = TestBed.createComponent(ArchiveRequestNoticeComponent);
    fixture.componentRef.setInput('job', { id: 'agt-1', key: 'AGT-1', watchPath: '/repo', ...job } as TaskInfo);
    fixture.detectChanges();
    return { fixture, archive, root: fixture.nativeElement as HTMLElement };
  }

  it('shows the open request on a completed card and confirms it as an archive override with the reason', () => {
    const { root, archive } = render({ state: '6-completed', archiveRequest: request });
    expect(root.querySelector('[data-testid=archive-request-reason]')?.textContent)
      .toContain('service-account:sa_ops asks to archive this card: Owner asked to drop the abandoned delivery.');
    (root.querySelector('[data-testid=archive-request-confirm]') as HTMLButtonElement).click();
    expect(archive).toHaveBeenCalledExactlyOnceWith('agt-1',
      'Owner confirmed the archive request of service-account:sa_ops: Owner asked to drop the abandoned delivery.', '/repo');
  });

  it('stays hidden outside Completed and shows the server refusal', () => {
    expect(render({ state: '7-archive', archiveRequest: request }).root.querySelector('[data-testid=archive-request-notice]')).toBeNull();
    TestBed.resetTestingModule();
    const refused = vi.fn(() => throwError(() => ({ error: { error: 'operator-authority-required',
      message: 'archiveOverride needs project.cards.override in this project.' } })));
    const { root, fixture } = render({ state: '6-completed', archiveRequest: request }, refused);
    (root.querySelector('[data-testid=archive-request-confirm]') as HTMLButtonElement).click();
    fixture.detectChanges();
    expect(root.querySelector('[data-testid=archive-request-error]')?.textContent)
      .toContain('archiveOverride needs project.cards.override in this project.');
  });
});
