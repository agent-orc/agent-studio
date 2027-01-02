import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import type { TaskInfo, TaskTestRunEvidence } from '../../../../models/task.model';
import { CardTestsService } from '../../services/card-tests.service';
import type { TaskDetailComponent } from '../../task-detail';
import { TaskTestsTabComponent } from './tests';

const evidence = { runId: 'run-1', runCommit: 'abcdef12', runState: 'finished', runResult: 'passed', matchQuality: 'exact',
  direction: 'none', distance: 0, diffContained: true, evidenceState: 'proven', awaitingEvidence: false,
  summary: 'Proven by run-1' } as unknown as TaskTestRunEvidence;

function render(testEvidence: TaskTestRunEvidence | null): HTMLElement {
  TestBed.configureTestingModule({
    providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([]), CardTestsService],
  });
  const fixture = TestBed.createComponent(TaskTestsTabComponent);
  const info = { id: 'DEMO-7', key: 'DEMO-7', taskKey: 'demo::DEMO-7', projectName: 'Demo', watchPath: '/demo',
    state: '5-human-review', commits: [], testEvidence } as unknown as TaskInfo;
  fixture.componentRef.setInput('card', { detail: signal({ info, reviewEvidence: [] }), team: { value: signal(null) } } as unknown as TaskDetailComponent);
  fixture.detectChanges();
  return fixture.nativeElement as HTMLElement;
}

describe('TaskTestsTabComponent', () => {
  it('keeps the evidence with its reports and the quality panel below the new panels', () => {
    const element = render(evidence);
    expect([...element.children].map(child => child.tagName)).toEqual(['APP-CARD-TESTS', 'SECTION', 'APP-QUALITY-PANEL']);
    expect(element.querySelector('[data-testid="evidence-tab-test-evidence"]')?.getAttribute('data-evidence-state')).toBe('proven');
  });

  it('has no empty evidence panel', () => {
    expect([...render(null).children].map(child => child.tagName)).toEqual(['APP-CARD-TESTS', 'APP-QUALITY-PANEL']);
  });
});
