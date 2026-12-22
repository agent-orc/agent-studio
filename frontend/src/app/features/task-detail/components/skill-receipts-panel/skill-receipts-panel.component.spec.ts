import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import type { TaskSkillReceipt } from '../../../../models/task-core.model';
import type { TaskInfo } from '../../../../models/task.model';
import { SkillReceiptsPanelComponent } from './skill-receipts-panel.component';

const url = '/api/tasks/AGT-7/details/skills?project=Demo';

function task(state = '3-progress'): TaskInfo {
  return { id: 'AGT-7', key: 'AGT-7', projectName: 'Demo', state } as TaskInfo;
}

function receipt(revision: number, reasons: Record<string, string>, attempt = 1): TaskSkillReceipt {
  return {
    attempt, file: `skill-selection-${'a'.repeat(24)}-r${revision}.json`, writtenUtc: '2026-12-21T09:00:00Z',
    receipt: {
      attemptId: `attempt-${attempt}`, mode: 'coding', roleId: 'developer', revision,
      candidates: Object.entries(reasons).map(([skillId, reason]) => ({
        skillId, version: '1.0.0', contentDigest: 'b'.repeat(64), tokenCount: 1250, reason,
      })),
    },
  };
}

function setup(): { fixture: ComponentFixture<SkillReceiptsPanelComponent>; http: HttpTestingController; element: HTMLElement } {
  TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
  const fixture = TestBed.createComponent(SkillReceiptsPanelComponent);
  fixture.componentRef.setInput('task', task());
  fixture.detectChanges();
  return { fixture, http: TestBed.inject(HttpTestingController), element: fixture.nativeElement as HTMLElement };
}

describe('SkillReceiptsPanelComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('lists both revisions of an attempt with the extension marked and the omitted skill with its reason', () => {
    const { fixture, http, element } = setup();
    expect(element.querySelector('app-loading-surface')).not.toBeNull();
    http.expectOne(url).flush({ data: { unreadable: [], receipts: [
      receipt(1, { 'studio/dotnet': 'excluded-trigger', 'studio/angular': 'included', 'studio/design': 'omitted-budget' }),
      receipt(2, { 'studio/dotnet': 'extension', 'studio/angular': 'included', 'studio/design': 'omitted-budget' }),
    ] } });
    fixture.detectChanges();

    const first = element.querySelector('[data-testid="skill-revision-1-r1"]')!;
    const second = element.querySelector('[data-testid="skill-revision-1-r2"]')!;
    expect(first.textContent).toContain('selection at launch');
    expect(second.textContent).toContain('delivery check');
    // Delivered skills come first in each revision.
    expect([...first.querySelectorAll('li')].map(row => row.getAttribute('data-testid')))
      .toEqual(['skill-entry-studio/angular', 'skill-entry-studio/dotnet', 'skill-entry-studio/design']);
    expect(first.querySelector('[data-testid="skill-reason-studio/dotnet"]')?.textContent).toContain('Omitted · no trigger path');
    expect(second.querySelector('[data-testid="skill-reason-studio/dotnet"]')?.textContent).toContain('Extension');
    expect(second.querySelector('[data-testid="skill-reason-studio/design"]')?.textContent).toContain('Omitted · over budget');
    const angular = second.querySelector('[data-testid="skill-entry-studio/angular"]')!;
    expect(angular.textContent).toContain('v1.0.0');
    expect(angular.textContent).toContain('bbbbbbbbbbbb');
    expect(angular.textContent).toContain('≈1,250 tokens');
    expect(angular.querySelector('a')?.getAttribute('href')).toContain('/workspace/team/skills?skill=studio%2Fangular');
  });

  it('lists a required skill as delivered and an unrequired dependency as omitted', () => {
    const { fixture, http, element } = setup();
    http.expectOne(url).flush({ data: { unreadable: [], receipts: [
      receipt(1, { 'fixture/ui': 'excluded-dependency', 'studio/dotnet': 'included', 'fixture/core': 'required-by' }),
    ] } });
    fixture.detectChanges();

    const revision = element.querySelector('[data-testid="skill-revision-1-r1"]')!;
    expect([...revision.querySelectorAll('li')].map(row => row.getAttribute('data-testid')))
      .toEqual(['skill-entry-studio/dotnet', 'skill-entry-fixture/core', 'skill-entry-fixture/ui']);
    expect(revision.querySelector('[data-testid="skill-reason-fixture/core"]')?.textContent).toContain('Required');
    expect(revision.querySelector('[data-testid="skill-reason-fixture/ui"]')?.textContent).toContain('Omitted · not required');
  });

  it('says no skills were delivered when the card has no receipt', () => {
    const { fixture, http, element } = setup();
    http.expectOne(url).flush({ data: { receipts: [], unreadable: [] } });
    fixture.detectChanges();

    expect(element.querySelector('[data-testid="skill-receipts-empty"]')?.textContent).toContain('No skills delivered');
  });

  it('retries a failed read and reloads when the card changes lane', () => {
    const { fixture, http, element } = setup();
    http.expectOne(url).flush('boom', { status: 500, statusText: 'Server Error' });
    fixture.detectChanges();
    const retry = element.querySelector<HTMLButtonElement>('[role="alert"] button')!;
    expect(retry.textContent).toContain('Retry');

    retry.click();
    fixture.detectChanges();
    http.expectOne(url).flush({ data: { receipts: [receipt(1, { 'studio/angular': 'included' })], unreadable: ['x.json'] } });
    fixture.detectChanges();
    expect(element.querySelector('[data-testid="skill-attempt-1"]')).not.toBeNull();
    expect(element.querySelector('[data-testid="skill-receipts-unreadable"]')?.textContent).toContain('x.json');

    fixture.componentRef.setInput('task', task('3-progress'));
    fixture.detectChanges();
    http.expectNone(url);
    fixture.componentRef.setInput('task', task('4-auto-review'));
    fixture.detectChanges();
    // The same card keeps its rows while the refresh is in flight.
    expect(element.querySelector('[data-testid="skill-attempt-1"]')).not.toBeNull();
    http.expectOne(url).flush({ data: { receipts: [], unreadable: [] } });
  });
});
