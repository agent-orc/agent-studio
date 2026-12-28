import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { DevelopStateIndicatorComponent } from './develop-state-indicator.component';

describe('DevelopStateIndicatorComponent', () => {
  beforeEach(() => TestBed.configureTestingModule({
    imports: [DevelopStateIndicatorComponent],
    providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
  }));

  it('keeps a line stop acute while a verification run is running', async () => {
    const fixture = TestBed.createComponent(DevelopStateIndicatorComponent);
    fixture.componentRef.setInput('project', 'demo');
    fixture.detectChanges();
    const requests = TestBed.inject(HttpTestingController);
    requests.expectOne('/api/develop-states').flush([{ project: 'demo', developState: 'running', lineStop: 'Prepare failed', quarantinedCount: 2 }]);
    await fixture.whenStable();
    expect(fixture.componentInstance.tone()).toBe('danger');
    expect(fixture.componentInstance.label()).toBe('Last full run failed');
    expect(fixture.componentInstance.detail()).toContain('Prepare failed');
    requests.verify();
    fixture.destroy();
  });

  it('calls a red value without a line stop not verified instead of green or stopped', async () => {
    const fixture = TestBed.createComponent(DevelopStateIndicatorComponent);
    fixture.detectChanges();
    const requests = TestBed.inject(HttpTestingController);
    requests.expectOne('/api/develop-states').flush([{ project: 'demo', developState: 'red', lineStop: null, quarantinedCount: 1 }]);
    await fixture.whenStable();
    expect(fixture.componentInstance.tone()).toBe('warning');
    expect(fixture.componentInstance.label()).toBe('Develop not verified · 1 quarantined');
    requests.verify();
    fixture.destroy();
  });

  async function shown(rows: object[]) {
    const fixture = TestBed.createComponent(DevelopStateIndicatorComponent);
    fixture.detectChanges();
    TestBed.inject(HttpTestingController).expectOne('/api/develop-states').flush(rows);
    await fixture.whenStable();
    const { label, tone, row } = fixture.componentInstance;
    const result = { label: label(), tone: tone(), project: row()?.project };
    fixture.destroy();
    return result;
  }

  it.each([
    ['running', 2, 'Develop running', 'running'],
    ['green', 0, 'Develop green', 'success'],
    ['green', 2, 'Develop green · 2 quarantined', 'warning'],
    ['inconclusive', 0, 'Develop not verified', 'neutral'],
    ['inconclusive', 2, 'Develop not verified · 2 quarantined', 'neutral'],
    ['red', 0, 'Develop not verified', 'warning'],
  ])('shows %s with %i quarantined tests as "%s" in tone %s', async (developState, quarantinedCount, label, tone) => {
    expect(await shown([{ project: 'demo', developState, lineStop: null, quarantinedCount }]))
      .toEqual({ label, tone, project: 'demo' });
  });

  it('picks the most acute row without a selected project', async () => {
    const row = (project: string, developState: string | null, lineStop: string | null = null) => ({ project, developState, lineStop });
    const rows = [row('none', null), row('green', 'green'), row('inconclusive', 'inconclusive'), row('red', 'red'),
      row('running', 'running'), row('stopped', 'red', 'Prepare failed')];
    expect((await shown(rows)).project).toBe('stopped');
    expect((await shown(rows.slice(0, 5))).project).toBe('running');
    expect((await shown([rows[0], rows[1], rows[3]])).project).toBe('red');
    expect((await shown(rows.slice(0, 3))).project).toBe('inconclusive');
    expect((await shown(rows.slice(0, 2))).project).toBe('green');
    expect((await shown(rows.slice(0, 1))).project).toBe('none');
  });
});
