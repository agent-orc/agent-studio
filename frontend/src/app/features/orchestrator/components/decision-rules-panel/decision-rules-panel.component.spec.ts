import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting, type TestRequest } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { of } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TaskService } from '../../../../services/task.service';
import { DECISION_RULE_TRIGGERS, DecisionRulesPanelComponent } from './decision-rules-panel.component';

const workspace = {
  id: 'ws-test', displayName: 'Test workspace', sortOrder: 0, isDefault: true,
  color: null, createdAt: '2026-10-15T10:00:00Z', projects: [],
};
const rulesUrl = '/api/workspaces/ws-test/decision-rules';
const receiptsUrl = '/api/orchestration/decision-receipts?workspaceId=ws-test&limit=20';
const spendUrl = '/api/orchestration/decision-receipts/spend?workspaceId=ws-test';

class TaskServiceStub {
  workspaceCalls = 0;
  getRegistryWorkspaces() {
    this.workspaceCalls++;
    return of([workspace]);
  }
}

const WAIT = { timeout: 15_000, interval: 5 };

describe('DecisionRulesPanelComponent', () => {
  let http: HttpTestingController;
  let tasks: TaskServiceStub;

  beforeEach(() => {
    tasks = new TaskServiceStub();
    TestBed.configureTestingModule({
      imports: [DecisionRulesPanelComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: TaskService, useValue: tasks },
      ],
    });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  function nextRequest(url: string): Promise<TestRequest> {
    return vi.waitFor(() => http.expectOne(url), WAIT);
  }

  async function render(view: object) {
    const fixture = TestBed.createComponent(DecisionRulesPanelComponent);
    fixture.detectChanges();
    (await nextRequest(rulesUrl)).flush(view);
    (await nextRequest(receiptsUrl)).flush([
      { receiptId: 'odr_host', taskId: null, hostId: 'runner_1', profile: 'capacity-check', chosenAction: 'observe',
        model: 'gpt-6-sol', inputTokens: 100, outputTokens: 20, estimatedUsd: 0.01, evidenceRef: '/r/odr_host' },
      { receiptId: 'odr_card', taskId: 'AGT-1', hostId: null, profile: 'CodingCompletion', chosenAction: 'prepare',
        model: 'gpt-6-sol', inputTokens: 100, outputTokens: 20, estimatedUsd: 0.01, evidenceRef: '/r/odr_card' },
    ]);
    http.expectOne(spendUrl).flush({ occurrences: 2, inputTokens: 200, outputTokens: 40, pricedUsd: 0.02, unknownPriceCalls: 0 });
    await vi.waitFor(() => expect(fixture.componentInstance.view()).not.toBeNull(), WAIT);
    fixture.detectChanges();
    return fixture;
  }

  it('loads workspaces through the task service and lists only card-free host history', async () => {
    const fixture = await render({ activeVersionId: null, versions: [], hardFloors: [] });
    expect(tasks.workspaceCalls).toBe(1);
    http.expectNone('/api/workspaces');
    expect(fixture.componentInstance.hostHistory().map(row => row.receiptId)).toEqual(['odr_host']);
    expect(fixture.nativeElement.textContent).toContain('platform defaults');
    expect(fixture.nativeElement.querySelector('[data-testid="decision-rules-degraded"]')).toBeNull();
  });

  it('shows a degraded rule store and its quarantined records', async () => {
    const fixture = await render({ activeVersionId: null, versions: [], hardFloors: [],
      degraded: true, quarantined: ['version-drv_bad.json'] });
    const alert = fixture.nativeElement.querySelector('[data-testid="decision-rules-degraded"]');
    expect(alert?.textContent).toContain('version-drv_bad.json');
  });

  it('shows the typed proxy-profile refusal', async () => {
    const fixture = TestBed.createComponent(DecisionRulesPanelComponent);
    fixture.detectChanges();
    (await nextRequest(rulesUrl)).flush(
      { code: 'decision-rules-not-on-proxy-profile', message: 'The standalone Task Server owns workspaces.' },
      { status: 409, statusText: 'Conflict' });
    await vi.waitFor(() => expect(fixture.componentInstance.error())
      .toBe('The standalone Task Server owns workspaces.'), WAIT);
  });

  it('shows an error when host history or spend cannot load', async () => {
    const fixture = TestBed.createComponent(DecisionRulesPanelComponent);
    fixture.detectChanges();
    (await nextRequest(rulesUrl)).flush({ activeVersionId: null, versions: [], hardFloors: [] });
    (await nextRequest(receiptsUrl)).flush({ message: 'Receipt store unavailable.' },
      { status: 503, statusText: 'Service Unavailable' });
    http.expectOne(spendUrl).flush({}, { status: 500, statusText: 'Server Error' });
    await vi.waitFor(() => expect(fixture.componentInstance.view()).not.toBeNull(), WAIT);
    fixture.detectChanges();
    const alert = fixture.nativeElement.querySelector('[data-testid="decision-rules-history-error"]');
    expect(alert?.textContent).toContain('Receipt store unavailable.');
    expect(alert?.textContent).toContain('Could not load workspace decision spend.');
    expect(fixture.componentInstance.error()).toBeNull();
  });

  it('drafts a new rule from the closed trigger list with the configured model', async () => {
    const fixture = await render({ activeVersionId: null, versions: [], hardFloors: [] });
    const component = fixture.componentInstance;
    component.addRule();
    fixture.detectChanges();
    const options = [...fixture.nativeElement.querySelectorAll('.rules__row select')[0].options]
      .map((option: HTMLOptionElement) => option.value);
    expect(options).toEqual([...DECISION_RULE_TRIGGERS]);
    component.updateRule(0, 'id', 'queue-pressure');
    component.updateRule(0, 'factId', 'host.queue');
    component.reason.set('Watch queue pressure');
    const draft = component.draft();
    const request = await nextRequest(`${rulesUrl}/versions`);
    expect(request.request.method).toBe('POST');
    expect(request.request.body.rules).toEqual([expect.objectContaining({
      id: 'queue-pressure', trigger: 'capacity-check', factId: 'host.queue', model: null,
    })]);
    request.flush({ versionId: 'drv_new', parentVersionId: null, actor: 'operator', reason: 'Watch queue pressure',
      diff: 'queue-pressure', createdAt: '2026-10-15T10:00:00Z', rules: request.request.body.rules });
    await draft;
    expect(component.draftId()).toBe('drv_new');
  });

  it('shows deep review as an editable decision with a reasoning level', async () => {
    const fixture = await render({ activeVersionId: null, versions: [], hardFloors: [] });
    const component = fixture.componentInstance;
    component.addRule();
    component.updateRule(0, 'trigger', 'deep-review');
    component.updateRule(0, 'factId', 'review.changed-lines');
    component.updateRule(0, 'candidateActions', 'prepare');
    component.updateRule(0, 'thinkingLevel', 'xhigh');
    fixture.detectChanges();
    const triggers = [...fixture.nativeElement.querySelectorAll('.rules__row select')[0].options]
      .map((option: HTMLOptionElement) => option.value);
    expect(triggers).toContain('deep-review');
    expect(fixture.nativeElement.textContent).toContain('Review reasoning');
    expect(component.rules()[0]).toEqual(expect.objectContaining({
      trigger: 'deep-review', factId: 'review.changed-lines',
      candidateActions: ['prepare'], thinkingLevel: 'xhigh',
    }));
  });
});
