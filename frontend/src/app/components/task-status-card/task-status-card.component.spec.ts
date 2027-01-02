import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { TaskStatusCardComponent, runStatusTone } from './task-status-card.component';
import { TaskStatusCardPopover } from './task-status-card-popover.service';
import type { TaskInfo } from '../../models/task.model';

function fixtureJob(overrides: Partial<TaskInfo> = {}): TaskInfo {
  const base: Partial<TaskInfo> = {
    id: 'demo-task',
    taskKey: 'C:/x::demo-task',
    key: 'ATP-001',
    title: 'A meaningful task title',
    state: '3-progress',
    order: 1,
    agent: 'claude',
    createdAt: new Date(Date.now() - 60_000).toISOString(),
    watchPath: 'C:/x',
    projectName: 'agent-taskboard',
    folderPath: 'C:/x/3-progress/demo-task',
    lastActivity: new Date(Date.now() - 60_000).toISOString(),
    sessionName: null,
    model: 'claude-opus-4-7',
    cliType: 'claude',
    useOwnSession: null,
    lastUsage: null,
    execution: null,
    commit: null,
  };
  return { ...(base as TaskInfo), ...overrides };
}

describe('TaskStatusCardComponent', () => {
  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [TaskStatusCardComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
  });

  it('changes the reader line and provenance when the same card refreshes', () => {
    const fixture = TestBed.createComponent(TaskStatusCardComponent);
    const host = fixture.nativeElement as HTMLElement;
    const line = () => host.querySelector('[data-testid="task-status-card-summary"]')?.textContent;
    fixture.componentRef.setInput('job', fixtureJob({ summary: 'Check the receipt. The full plan follows.' }));
    fixture.detectChanges();
    expect(line()).toBe('Check the receipt.');
    fixture.componentRef.setInput('job', fixtureJob({ shortVersion: 'Review the latest receipt.', shortVersionGenerated: true }));
    fixture.detectChanges();
    expect(line()).toContain('Review the latest receipt.');
    expect(line()).toContain('Generated');
    fixture.componentRef.setInput('job', fixtureJob({ shortVersion: 'Please accept the new receipt.' }));
    fixture.detectChanges();
    expect(line()).toBe('Please accept the new receipt.');
  });

  it('renders chips, facts, and the title for a job', () => {
    const fixture = TestBed.createComponent(TaskStatusCardComponent);
    fixture.componentRef.setInput('job', fixtureJob());
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector('[data-testid="task-status-card-title"]')?.textContent).toContain(
      'A meaningful task title',
    );
    expect(root.querySelector('[data-testid="task-status-card-lane"]')?.textContent).toContain(
      'In Progress',
    );
    expect(root.querySelector('[data-testid="task-status-card-project"]')?.textContent).toContain(
      'agent-taskboard',
    );
    expect(root.querySelector('[data-testid="task-status-card-model"]')?.textContent).toContain(
      'claude-opus-4-7',
    );
  });

  it('falls back to "CLI default" when no model is set', () => {
    const fixture = TestBed.createComponent(TaskStatusCardComponent);
    fixture.componentRef.setInput('job', fixtureJob({ model: null }));
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector('[data-testid="task-status-card-model"]')?.textContent).toContain(
      'CLI default',
    );
  });

  it('hides the run line when no execution is recorded', () => {
    const fixture = TestBed.createComponent(TaskStatusCardComponent);
    fixture.componentRef.setInput('job', fixtureJob({ execution: null }));
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector('[data-testid="task-status-card-run"]')).toBeNull();
  });
});

describe('runStatusTone', () => {
  it('maps execution statuses and falls back to neutral', () => {
    expect(runStatusTone('running')).toBe('running');
    expect(runStatusTone('completed')).toBe('success');
    expect(runStatusTone('failed')).toBe('danger');
    expect(runStatusTone('stopped')).toBe('neutral');
    expect(runStatusTone('cancelled')).toBe('neutral');
    expect(runStatusTone('paused-later')).toBe('neutral');
    expect(runStatusTone(null)).toBe('neutral');
  });
});

describe('TaskStatusCardPopover', () => {
  it('discards the first hover when the pointer leaves before the card loads', async () => {
    TestBed.configureTestingModule({
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    const popover = TestBed.inject(TaskStatusCardPopover);
    const anchor = document.createElement('button');
    const otherAnchor = document.createElement('button');
    document.body.append(anchor, otherAnchor);
    const job = fixtureJob();
    const host = () => document.querySelector('[data-testid="task-status-card-popover"]');

    try {
      popover.show(anchor, job);
      popover.markHoverLeave(anchor);
      popover.markHoverEnter();
      await vi.dynamicImportSettled();
      expect(host()).toBeNull();

      popover.show(otherAnchor, job);
      expect(host()?.textContent).toContain(job.title);
    } finally {
      popover.hide(null);
      host()?.remove();
      anchor.remove();
      otherAnchor.remove();
    }
  });
});
