import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { CUSTOM_ELEMENTS_SCHEMA, provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { ShortBriefResponse } from '../../../../models/short-brief';
import type { TaskInfo } from '../../../../models/task.model';
import type { TaskRefinementEntry } from '../../../run-timeline';
import { LayoutPanesService } from '../../services/layout-panes.service';
import type { TaskDetailComponent } from '../../task-detail';
import { TaskPromptSectionComponent } from '../prompt/prompt';
import { TaskBriefTabComponent } from './brief';

const URL = '/api/tasks/AGT-9001/short-brief';
const NONE: ShortBriefResponse = { brief: null, changed: false, waiting: false, canRequest: false, gaveUp: false };
const READY: ShortBriefResponse = { ...NONE, brief: {
  goal: 'Readers see their loans.', built: ['A page'], accepted: ['Three rows', 'A new date'],
  leftOut: [{ line: 'Reminders', key: 'AGT-9102' }, { line: 'Fees', key: null }], source: 'model', writtenAt: '2026-12-28T00:00:00Z',
} };
const order = (id: string, source: TaskRefinementEntry['source'], markdown: string): TaskRefinementEntry =>
  ({ id, at: '2026-12-28T04:33:00', actor: source === 'orchestrator-history' ? 'system' : 'operator', reason: null, markdown, source, runIndex: null });

describe('TaskBriefTabComponent', () => {
  const prompt = signal('## Goal\n\nReaders see their loans.\n\n## Do\n\n1. Add a page.');
  const routeDetailTab = signal<string | null>(null);

  beforeEach(() => {
    vi.useFakeTimers();
    routeDetailTab.set(null);
    TestBed.configureTestingModule({
      imports: [TaskBriefTabComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), LayoutPanesService],
    }).overrideComponent(TaskBriefTabComponent, {
      remove: { imports: [TaskPromptSectionComponent] }, add: { schemas: [CUSTOM_ELEMENTS_SCHEMA] },
    });
  });
  afterEach(() => vi.useRealTimers());

  function open() {
    const fixture = TestBed.createComponent(TaskBriefTabComponent);
    const info = { id: 'AGT-9001', taskKey: 'k', watchPath: '/p', state: '6-completed', briefCheck: null } as unknown as TaskInfo;
    fixture.componentRef.setInput('card', {
      detail: () => ({ info, promptMarkdown: prompt() }), routeDetailTab, team: { value: signal(null) },
      refinements: signal([order('a', 'prompt-history', 'First order'), order('b', 'orchestrator-history', 'Steering'), order('c', 'run-log', 'Second order')]),
    } as unknown as TaskDetailComponent);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const element: HTMLElement = fixture.nativeElement;
    return {
      fixture, http, element,
      find: (id: string) => element.querySelector<HTMLElement>(`[data-testid="${id}"]`),
      all: (id: string) => [...element.querySelectorAll<HTMLElement>(`[data-testid="${id}"]`)],
      answer: (method: string, view: ShortBriefResponse) => {
        http.expectOne(request => request.method === method && request.url === URL).flush(view);
        fixture.detectChanges();
      },
    };
  }

  it('opens in Short and shows the full text with the newest order first after a click', () => {
    const tab = open();
    tab.answer('GET', READY);
    expect(tab.find('short-brief-goal')?.textContent).toContain('2 further orders came after the start. They are in the full version.');
    expect(tab.element.querySelectorAll('[data-testid="short-brief-accepted"] li')).toHaveLength(2);
    expect(tab.find('short-brief-left-out')?.querySelector('a')?.getAttribute('href')).toBe('#/tasks/AGT-9102');
    expect(tab.find('short-brief-left-out')?.textContent).toContain('no card');
    expect(tab.element.querySelector('app-task-prompt-section')).toBeNull();

    tab.find('brief-form-full')!.click();
    tab.fixture.detectChanges();
    expect(tab.find('brief-form-full')?.textContent).toContain('Full 10 words');
    expect(tab.all('brief-section').map(section => section.querySelector('h2')?.textContent)).toEqual(['Goal', 'Do']);
    expect(tab.all('brief-order').map(panel => panel.textContent)).toEqual([
      expect.stringContaining('Second order'), expect.stringContaining('First order')]);
    expect(tab.all('brief-order')[0].textContent).toContain('28 Dec, 04:33, Operator');
    expect(tab.element.querySelector('app-task-prompt-section')).not.toBeNull();
  });

  it('asks once for a finished card without a short brief and keeps the full text when it arrives', () => {
    const tab = open();
    tab.answer('GET', { ...NONE, canRequest: true });
    tab.answer('POST', { ...NONE, waiting: true });
    expect(tab.find('brief-form-short')).toBeNull();
    expect(tab.find('brief-note')?.textContent).toContain('is being written');
    vi.advanceTimersByTime(5_000);
    tab.answer('GET', READY);
    expect(tab.find('brief-form-short')).not.toBeNull();
    expect(tab.all('brief-section')).toHaveLength(2);
    vi.advanceTimersByTime(60_000);
    tab.http.verify();
  });

  it('shows the full text and the note while the brief is newer than the short version', () => {
    const tab = open();
    tab.answer('GET', { ...NONE, changed: true });
    expect(tab.find('brief-note')?.textContent).toBe('The brief changed. The short version follows.');
    expect(tab.all('brief-section')).toHaveLength(2);
    vi.advanceTimersByTime(15_000);
    tab.http.expectOne(request => request.url === URL).flush('', { status: 502, statusText: 'Bad gateway' });
    vi.advanceTimersByTime(15_000);
    tab.answer('GET', READY);
    expect(tab.find('brief-note')).toBeNull();
  });

  it('shows the full text when the answer fails', () => {
    const tab = open();
    tab.http.expectOne(URL + '?watchPath=/p').flush('', { status: 500, statusText: 'Error' });
    tab.fixture.detectChanges();
    expect(tab.all('brief-section')).toHaveLength(2);
  });

  it('leads a link to a document below the full text', () => {
    const tab = open();
    TestBed.inject(LayoutPanesService).openPromptTab('description');
    tab.answer('GET', READY);
    expect(tab.element.querySelector('app-task-prompt-section')).not.toBeNull();
  });
});
