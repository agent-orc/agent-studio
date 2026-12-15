import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it } from 'vitest';
import type { GroupedJobs, TaskInfo } from '../../../../models/task.model';
import { TaskService } from '../../../../services/task.service';
import { RunDevelopmentComponent } from './run-development';

function card(state: string, id: string, enteredLaneAt = new Date().toISOString()): TaskInfo {
  return { id, key: id, taskKey: `P::${id}`, title: `Title ${id}`, state, projectName: 'P', enteredLaneAt,
    lastActivity: enteredLaneAt, model: null, cliType: null } as TaskInfo;
}

const GROUPED: GroupedJobs = {
  backlog: [], preparation: [], orchestratorPrep: [], failedPickup: [], codeNotComplete: [], humanReview: [], escalated: [],
  review: [], archive: [],
  ready: [card('2-ready', 'R-2'), card('2-ready', 'R-1', '2026-01-01T00:00:00Z')],
  progress: [card('3-progress', 'P-1')], autoReview: [card('4-auto-review', 'A-1')],
  completed: [card('6-completed', 'C-1'), card('6-completed', 'C-0', '2026-01-01T00:00:00Z')],
};

function text(root: HTMLElement, testid: string): string {
  return root.querySelector(`[data-testid="${testid}"]`)?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
}

describe('RunDevelopmentComponent (AGT-5023)', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  async function render(view: 'overview' | 'completed', matrix: object = { environmentKinds: [], projects: [] }): Promise<HTMLElement> {
    await TestBed.configureTestingModule({
      imports: [RunDevelopmentComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    TestBed.inject(TaskService).grouped.set(GROUPED);
    const fixture = TestBed.createComponent(RunDevelopmentComponent);
    fixture.componentRef.setInput('view', view);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/deploy/matrix').flush(matrix);
    http.expectOne('/api/operations/deploy-records?offset=0&limit=25').flush({ items: [], total: 0, offset: 0 });
    http.expectOne('/api/develop-states').flush([{ project: 'P', developState: 'red', lastGreenSha: 'abcdef1234567', quarantinedCount: 2, lineStop: null }]);
    fixture.detectChanges();
    await fixture.whenStable();
    return fixture.nativeElement as HTMLElement;
  }

  it('counts the board lanes and lists running and Ready cards from the board feed', async () => {
    const root = await render('overview');
    expect(text(root, 'run-kpi-progress-value')).toBe('1');
    expect(text(root, 'run-kpi-ready-value')).toBe('2');
    expect(text(root, 'run-kpi-completed-value')).toBe('1');
    expect(root.querySelectorAll('[data-testid="run-running-row"]')).toHaveLength(2);
    expect([...root.querySelectorAll('[data-testid="run-ready-row"] .run-key')].map(node => node.textContent)).toEqual(['R-1', 'R-2']);
    expect(text(root, 'run-development-develop')).toContain('abcdef123');
  });

  it('names the missing source instead of a production figure when the matrix has no installation', async () => {
    const root = await render('overview');
    expect(text(root, 'run-kpi-production')).toContain('reports no Studio installation');
    expect(root.querySelector('[data-testid="run-development-after-deploy"]')).toBeNull();
  });

  it('lists recently completed cards newest first', async () => {
    const root = await render('completed');
    expect([...root.querySelectorAll('[data-testid="run-completed-row"] .run-key')].map(node => node.textContent)).toEqual(['C-1', 'C-0']);
  });
});
