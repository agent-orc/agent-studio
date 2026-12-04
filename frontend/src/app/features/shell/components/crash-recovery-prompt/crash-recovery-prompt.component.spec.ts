import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { assert, describe, expect, it, vi } from 'vitest';
import { ModalStackService } from '@studio/ui/services/modal-stack.service';
import { NotificationService } from '@studio/ui/services/notification.service';
import { TaskService } from '../../../../services/task.service';
import { CrashRecoveryPromptComponent } from './crash-recovery-prompt.component';

describe('CrashRecoveryPromptComponent', () => {
  it('shows ref drift evidence and leaves no commit action', async () => {
    const drift = {
      id: 'drift', projectName: 'Demo', jobId: null, repoRoot: '/repo',
      reason: 'Checkout lags behind main by 1 commit (ref moved under the checkout).',
      message: 'rescue', files: ['deleted.txt', 'unique.txt'], unknownBlobs: ['unique.txt'],
      insertions: 2, deletions: 100, classification: 'ref-drift' as const,
      createdAt: '2026-07-01T00:00:00Z', detectedAt: '2026-10-11T00:00:00Z',
      indexLock: '.git/index.lock: 4 bytes, 30 seconds old',
    };
    const committed = vi.fn();
    await TestBed.configureTestingModule({
      imports: [CrashRecoveryPromptComponent],
      providers: [provideZonelessChangeDetection(), provideRouter([]),
        { provide: TaskService, useValue: {
          getPendingCrashRecoveries: () => of({ pending: [drift] }),
          commitCrashRecovery: committed,
          dismissCrashRecovery: () => of({ status: 'dismissed' }),
        } },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(CrashRecoveryPromptComponent);
    fixture.detectChanges();
    fixture.componentInstance.openRecovery();
    fixture.detectChanges();
    const dialog = document.querySelector('[data-testid="crash-recovery-prompt"]')!;
    expect(dialog.textContent).toContain('Checkout lags behind main by 1 commit');
    expect(dialog.textContent).toContain('2 files, 2 insertions, 100 deletions');
    expect(dialog.textContent).toContain('unique.txt');
    expect(dialog.textContent).toContain('Index lock found');
    expect(dialog.querySelector('[data-testid="crash-recovery-commit"]')).toBeNull();
    fixture.componentInstance.commit(drift);
    expect(committed).not.toHaveBeenCalled();
  });
  it('compiles and loads pending crash recovery items', async () => {
    await TestBed.configureTestingModule({
      imports: [CrashRecoveryPromptComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideRouter([]),
        {
          provide: TaskService,
          useValue: {
            getPendingCrashRecoveries: () => of({ pending: [] }),
            commitCrashRecovery: () => of({ status: 'committed', pending: null, commitSha: 'abc123', error: null }),
            dismissCrashRecovery: () => of({ status: 'dismissed', pending: null, commitSha: null, error: null }),
          },
        },
      ],
    }).compileComponents();

    const fixture = TestBed.createComponent(CrashRecoveryPromptComponent);
    fixture.detectChanges();

    expect(fixture.componentInstance).toBeTruthy();
    expect(fixture.componentInstance.pending()).toEqual([]);
  });

  it('leave-all dismisses every pending item in sequence and closes the dialog', async () => {
    const items = [
      { id: 'a', projectName: 'P1', jobId: null, reason: 'r', repoRoot: 'x', message: 'm', files: [], createdAt: '2026-07-18T00:00:00Z' },
      { id: 'b', projectName: 'P2', jobId: null, reason: 'r', repoRoot: 'y', message: 'm', files: [], createdAt: '2026-07-18T00:00:00Z' },
    ];
    const dismissed = vi.fn(() => of({ status: 'dismissed', pending: null, commitSha: null, error: null }));
    await TestBed.configureTestingModule({
      imports: [CrashRecoveryPromptComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideRouter([]),
        {
          provide: TaskService,
          useValue: {
            getPendingCrashRecoveries: () => of({ pending: items }),
            commitCrashRecovery: () => of({ status: 'committed', pending: null, commitSha: 'abc123', error: null }),
            dismissCrashRecovery: dismissed,
          },
        },
      ],
    }).compileComponents();

    const fixture = TestBed.createComponent(CrashRecoveryPromptComponent);
    fixture.detectChanges();
    expect(fixture.componentInstance.open()).toBe(false);
    // AGT-3835: the entry's name starts with its visible text.
    const entry = (fixture.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('[data-testid="crash-recovery-entry"]')!;
    expect(entry.textContent!.replace(/\s+/g, ' ').trim()).toBe('Recovery pending 2');
    expect(entry.getAttribute('aria-label')).toBe('Recovery pending 2, review 2 pending crash recovery items');
    fixture.componentInstance.openRecovery();
    fixture.detectChanges();
    expect(fixture.componentInstance.open()).toBe(true);

    // app-dialog renders into an overlay on document.body, not under the fixture.
    const button = document.querySelector<HTMLButtonElement>('[data-testid="crash-recovery-dismiss-all"]');
    expect(button).toBeTruthy();
    button!.click();
    fixture.detectChanges();

    expect(dismissed).toHaveBeenCalledTimes(2);
    expect(dismissed).toHaveBeenNthCalledWith(1, 'a');
    expect(dismissed).toHaveBeenNthCalledWith(2, 'b');
    expect(fixture.componentInstance.pending()).toEqual([]);
    expect(fixture.componentInstance.busyAll()).toBe(false);
    expect(fixture.componentInstance.open()).toBe(false);
  });

  it('keeps trivial sidecars out of the review dialog and bulk review action', async () => {
    const review = { id: 'review', projectName: 'Review', jobId: 'AGT-1', reason: 'r', repoRoot: 'x', message: 'm', files: ['source.ts'], createdAt: '2026-07-18T00:00:00Z', classification: 'review-required' as const };
    const trivial = { id: 'trivial', projectName: 'Sidecar', jobId: null, reason: 'r', repoRoot: 'y', message: 'm', files: ['docs/page.md.meta.json'], createdAt: '2026-07-18T00:00:00Z', classification: 'trivial' as const };
    const dismissed = vi.fn(() => of({ status: 'dismissed', pending: null, commitSha: null, error: null }));
    await TestBed.configureTestingModule({
      imports: [CrashRecoveryPromptComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideRouter([]),
        { provide: TaskService, useValue: {
          getPendingCrashRecoveries: () => of({ pending: [review, trivial] }),
          commitCrashRecovery: () => of({ status: 'committed', pending: null, commitSha: 'abc123', error: null }),
          dismissCrashRecovery: dismissed,
        } },
      ],
    }).compileComponents();

    const fixture = TestBed.createComponent(CrashRecoveryPromptComponent);
    fixture.detectChanges();
    const component = fixture.componentInstance;
    expect(component.reviewPending()).toEqual([review]);
    expect(component.trivialPending()).toEqual([trivial]);
    component.openRecovery();
    fixture.detectChanges();
    expect(document.querySelector('[data-testid="crash-recovery-item-review"]')).toBeTruthy();
    expect(document.querySelector('[data-testid="crash-recovery-item-trivial"]')).toBeNull();
    component.dismissAll();
    fixture.detectChanges();
    expect(dismissed).toHaveBeenCalledExactlyOnceWith('review');
    expect(component.pending()).toEqual([trivial]);
    expect(component.open()).toBe(false);
    expect(TestBed.inject(NotificationService).notifications().some(item => item.title === 'Crash recovery found read-evidence sidecars')).toBe(true);
  });

  it('closes on Escape locally and releases its modal-stack entry exactly once', async () => {
    const review = { id: 'review', projectName: 'Review', jobId: 'AGT-1', reason: 'r', repoRoot: 'x', message: 'm', files: ['source.ts'], createdAt: '2026-07-18T00:00:00Z', classification: 'review-required' as const };
    const committed = vi.fn(() => of({ status: 'committed', pending: null, commitSha: 'abc123', error: null }));
    const dismissed = vi.fn(() => of({ status: 'dismissed', pending: null, commitSha: null, error: null }));
    await TestBed.configureTestingModule({
      imports: [CrashRecoveryPromptComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideRouter([]),
        { provide: TaskService, useValue: {
          getPendingCrashRecoveries: () => of({ pending: [review] }),
          commitCrashRecovery: committed,
          dismissCrashRecovery: dismissed,
        } },
      ],
    }).compileComponents();

    const modalStack = TestBed.inject(ModalStackService);
    modalStack.clearForTest();
    // An unrelated overlay below the prompt must survive the prompt's cleanup.
    const disposeLower = modalStack.push('lower-overlay', () => true);
    const fixture = TestBed.createComponent(CrashRecoveryPromptComponent);
    fixture.detectChanges();
    const component = fixture.componentInstance;
    component.openRecovery();
    fixture.detectChanges();
    expect(modalStack.depth()).toBe(2);
    expect(modalStack.topId()).toBe('crash-recovery-prompt');

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
    fixture.detectChanges();
    expect(component.open()).toBe(false);
    expect(modalStack.depth()).toBe(1);
    expect(modalStack.topId()).toBe('lower-overlay');

    fixture.destroy();
    expect(modalStack.depth()).toBe(1);
    expect(committed).not.toHaveBeenCalled();
    expect(dismissed).not.toHaveBeenCalled();
    disposeLower();
    modalStack.clearForTest();
  });

  it('routes unattributed metadata sidecars to a non-blocking leave-uncommitted notification', async () => {
    const items = [
      {
        id: 'sidecar',
        projectName: 'Coding Agent Runner',
        jobId: null,
        reason: 'r',
        repoRoot: 'x',
        message: 'm',
        files: ['docs/runner.md.meta.json'],
        createdAt: '2026-07-30T00:00:00Z',
        classification: 'trivial' as const,
      },
    ];
    const dismissed = vi.fn(() => of({ status: 'dismissed', pending: null, commitSha: null, error: null }));
    await TestBed.configureTestingModule({
      imports: [CrashRecoveryPromptComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideRouter([]),
        {
          provide: TaskService,
          useValue: {
            getPendingCrashRecoveries: () => of({ pending: items }),
            commitCrashRecovery: () => of({ status: 'committed', pending: null, commitSha: 'abc123', error: null }),
            dismissCrashRecovery: dismissed,
          },
        },
      ],
    }).compileComponents();

    const fixture = TestBed.createComponent(CrashRecoveryPromptComponent);
    fixture.detectChanges();

    expect(fixture.componentInstance.open()).toBe(false);
    expect(fixture.componentInstance.trivialPending()).toEqual(items);
    expect(document.querySelector('[data-testid="crash-recovery-prompt"]')).toBeNull();
    const notification = TestBed.inject(NotificationService).notifications()[0];
    expect(notification.title).toBe('Crash recovery found read-evidence sidecars');
    expect(notification.actions?.map(action => action.label)).toEqual(['Leave uncommitted']);

    const callback = notification.actions?.[0]?.callback;
    assert.isDefined(callback, 'Expected a Leave uncommitted action callback');
    callback();
    expect(dismissed).toHaveBeenCalledWith('sidecar');
    expect(fixture.componentInstance.pending()).toEqual([]);
  });
});
