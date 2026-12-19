import { describe, expect, it, vi, beforeEach } from 'vitest';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { TaskResourceStatusComponent } from './task-resource-status.component';
import { LayoutPanesService } from '../../services/layout-panes.service';
import { TaskSelectionService } from '../../state/task-selection.service';
import { idleResources, nextResourceState, type ResourceStates } from '../../state/task-resource-states';

describe('TaskResourceStatusComponent', () => {
  let selection: TaskSelectionService;
  let layout: LayoutPanesService;

  beforeEach(async () => {
    localStorage.removeItem('taskboard.panesVisible');
    await TestBed.configureTestingModule({
      imports: [TaskResourceStatusComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        LayoutPanesService,
      ],
    }).compileComponents();
    selection = TestBed.inject(TaskSelectionService);
    layout = TestBed.inject(LayoutPanesService);
    selection.resourceStates.set(idleResources());
  });

  it('requests Git only once the Changes pane shows, and again after a reset to idle', () => {
    const load = vi.spyOn(selection, 'loadResource').mockImplementation(name =>
      selection.resourceStates.update(states => ({ ...states, [name]: { phase: 'loading', reason: null } })));
    layout.activePane.set('brief');
    const fixture = TestBed.createComponent(TaskResourceStatusComponent);
    fixture.detectChanges();
    TestBed.tick();
    expect(fixture.nativeElement.querySelector('[data-testid="task-resource-status"]')).toBeNull();
    expect(load).not.toHaveBeenCalled();

    layout.activePane.set('changes');
    TestBed.tick();
    TestBed.tick();
    expect(load).toHaveBeenCalledTimes(1);
    expect(load).toHaveBeenCalledWith('git');

    // A new task or core generation resets Git to idle while the pane stays open.
    selection.resourceStates.set(idleResources());
    TestBed.tick();
    expect(load).toHaveBeenCalledTimes(2);
  });

  it('announces each unavailable resource with its reason and its own retry', () => {
    const retry = vi.spyOn(selection, 'retryResource').mockImplementation(() => undefined);
    layout.activePane.set('brief');
    selection.resourceStates.set({ ...idleResources(),
      git: { phase: 'unavailable', reason: 'git-snapshot-pending' },
      documents: { phase: 'error', reason: 'Document request failed' } });
    const fixture = TestBed.createComponent(TaskResourceStatusComponent);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;

    expect(root.querySelector('[aria-live="polite"]')).not.toBeNull();
    const git = root.querySelector('[data-resource="git"]')!;
    expect(git.querySelector('[data-testid="task-resource-state-git"]')?.textContent).toContain('Git information unavailable');
    expect(git.querySelector('[data-testid="task-resource-state-git"]')?.getAttribute('data-tone')).toBe('warning');
    expect(git.textContent).toContain('The Git snapshot is still warming.');
    expect(root.querySelector('[data-testid="task-resource-state-documents"]')?.getAttribute('data-tone')).toBe('danger');
    expect(root.querySelectorAll('[data-testid^="task-resource-retry-"]')).toHaveLength(2);
    root.querySelector<HTMLButtonElement>('[data-testid="task-resource-retry-git"]')!.click();
    root.querySelector<HTMLButtonElement>('[data-testid="task-resource-retry-documents"]')!.click();
    expect(retry).toHaveBeenCalledWith('git');
    expect(retry).toHaveBeenCalledWith('documents');
  });

  it('announces a warming review projection and lets the operator retry it', () => {
    const retry = vi.spyOn(selection, 'retryResource').mockImplementation(() => undefined);
    layout.activePane.set('brief');
    selection.resourceStates.set({ ...idleResources(),
      review: { phase: 'warming', reason: 'review-projection-pending' } });
    const fixture = TestBed.createComponent(TaskResourceStatusComponent);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;

    const review = root.querySelector('[data-testid="task-resource-state-review"]')!;
    expect(review.textContent).toContain('Review information pending');
    expect(review.getAttribute('data-tone')).toBe('running');
    expect(root.textContent).toContain('The review projection is still warming.');
    root.querySelector<HTMLButtonElement>('[data-testid="task-resource-retry-review"]')!.click();
    expect(retry).toHaveBeenCalledWith('review');
  });

  it('AGT-5127: keeps each answered problem while its resource reloads and clears it on ready', () => {
    layout.activePane.set('brief');
    const answered: ResourceStates = { ...idleResources(),
      overview: { phase: 'error', reason: 'overview request failed' },
      documents: { phase: 'unavailable', reason: 'document-read-failed' },
      git: { phase: 'stale', reason: 'git-snapshot-restored' },
      usage: { phase: 'error', reason: 'usage request failed' },
      review: { phase: 'stale', reason: 'review-projection-pending' },
      history: { phase: 'warming', reason: 'task-index-warming' } };
    const names = Object.keys(answered) as (keyof ResourceStates)[];
    const reload = (states: ResourceStates) => Object.fromEntries(names.map(name =>
      [name, nextResourceState(states[name], 'loading', null)])) as ResourceStates;
    selection.resourceStates.set(answered);
    const fixture = TestBed.createComponent(TaskResourceStatusComponent);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const lines = () => [...root.querySelectorAll('[data-resource]')].map(line => line.textContent);
    const before = lines();
    expect(before).toHaveLength(6);

    // Two reloads in a row keep the first answer, not the in-flight state.
    selection.resourceStates.set(reload(reload(answered)));
    fixture.detectChanges();
    expect(lines()).toEqual(before);

    selection.resourceStates.update(states => ({ ...states, review: nextResourceState(states.review, 'ready', null) }));
    fixture.detectChanges();
    expect(root.querySelector('[data-resource="review"]')).toBeNull();
    expect(lines()).toHaveLength(5);

    // A reset to idle (new task or core generation) remembers nothing.
    selection.resourceStates.set(reload(idleResources()));
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="task-resource-status"]')).toBeNull();
  });
});
