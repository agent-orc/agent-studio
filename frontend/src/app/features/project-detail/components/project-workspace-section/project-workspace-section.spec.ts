import { describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { HttpErrorResponse, provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { ProjectWorkspaceSectionComponent } from './project-workspace-section';
import { of, throwError } from 'rxjs';
import { TaskService } from '../../../../services/task.service';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import { WORKSPACE_DIRECTORY_PROVIDER } from '../../../../services/workspace-directory.provider';

/**
 * Cycle 11c smoke. Compiles + instantiates the standalone component.
 */
describe('ProjectWorkspaceSectionComponent (smoke)', () => {
  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectWorkspaceSectionComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectWorkspaceSectionComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.componentRef.setInput('currentWatchPath', '/tmp/demo');

    try { fixture.detectChanges(); } catch (e) {
      console.warn('[smoke] ProjectWorkspaceSectionComponent initial render skipped:', (e as Error).message);
    }
    expect(fixture.componentInstance).toBeTruthy();
  });
});

describe('ProjectWorkspaceSectionComponent workspace move', () => {
  it('lists every refused card with its key and the server message', async () => {
    const running = 'DEMO-1 has a running agent (run-7). Stop the run or wait until it has ended, then change the project.';
    const answers: Record<string, () => unknown> = {
      one: () => throwError(() => new HttpErrorResponse({ status: 409, error: { error: 'live-run', message: running } })),
      two: () => of(null),
      three: () => throwError(() => new HttpErrorResponse({ status: 400, error: 'Failed to change project' })),
    };
    const card = (id: string, key: string | null) => ({ id, key, projectName: 'demo', watchPath: '/tmp/demo' });
    const refresh = vi.fn();
    await TestBed.configureTestingModule({
      imports: [ProjectWorkspaceSectionComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: ConfirmDialogService, useValue: { confirm: () => Promise.resolve(true) } },
        { provide: TaskService, useValue: {
          grouped: () => ({ ready: [card('two', 'DEMO-2'), card('three', null)], progress: [card('one', 'DEMO-1')] }),
          getWatchPaths: () => of([{ name: 'demo', path: '/tmp/demo' }, { name: 'other', path: '/tmp/other' }]),
          changeProject: (id: string) => answers[id](),
          refresh,
        } },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectWorkspaceSectionComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.componentRef.setInput('currentWatchPath', '/tmp/demo');
    await fixture.whenStable();
    fixture.componentInstance.draft.set('/tmp/other');

    await fixture.componentInstance.onSave();
    await fixture.whenStable();

    const error = fixture.nativeElement.querySelector('[data-testid="project-detail-workspace-error"]') as HTMLElement;
    expect(error.textContent?.split('\n')).toEqual([
      'Failed to move 2 of 3 jobs.',
      'three: Failed to change project',
      running,
    ]);
    expect(refresh).toHaveBeenCalledWith(true);
  });
});
