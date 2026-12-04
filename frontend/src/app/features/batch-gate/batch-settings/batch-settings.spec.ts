import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { describe, expect, it } from 'vitest';
import { BatchSettingsComponent } from './batch-settings';
import { batchSettings, redHalvingState } from '../testing/batch-fixtures';

describe('BatchSettingsComponent', () => {
  it('reconciles the response with edits made during the PUT, including individual advisor fields', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchSettingsComponent);
    fixture.componentRef.setInput('project', 'Demo');
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    const url = '/api/projects/Demo/batch-gate';
    http.expectOne(url).flush(batchSettings);
    http.expectOne(url + '/state?history=10').flush(redHalvingState);
    await fixture.whenStable();

    const component = fixture.componentInstance;
    component.update('maximumSize', 4);
    component.updateTags('Submitted ');
    component.advisor('model', ' model-before ');
    component.save();
    const put = http.expectOne({ method: 'PUT', url });
    expect(put.request.body).toMatchObject({ maximumSize: 4, urgentTags: ['Submitted'], advisor: { model: 'model-before' } });
    component.update('maximumSize', 6);
    component.updateTags('Draft, ');
    component.advisor('timeoutSeconds', 75);
    component.save();
    http.expectNone({ method: 'PUT', url });

    const confirmed = {
      ...batchSettings.settings, maximumSize: 4, urgentTags: ['submitted'],
      advisor: { ...batchSettings.settings.advisor, model: 'model-before', timeoutSeconds: 60 },
    };
    put.flush({ ...batchSettings, settings: confirmed });
    await fixture.whenStable();
    expect(component.settings()?.maximumSize).toBe(6);
    expect(component.tagsDraft()).toBe('Draft, ');
    expect(component.settings()?.advisor).toMatchObject({ model: 'model-before', timeoutSeconds: 75 });
    expect(component.saved()).toBe(false);
    expect(fixture.nativeElement.textContent).toContain('Confirmed value 4');
    expect(fixture.nativeElement.textContent).toContain('Confirmed value submitted');
    http.expectNone({ method: 'PUT', url });

    component.save();
    const nextPut = http.expectOne({ method: 'PUT', url });
    expect(nextPut.request.body).toMatchObject({ maximumSize: 6, urgentTags: ['Draft'], advisor: { model: 'model-before', timeoutSeconds: 75 } });
    nextPut.flush({ ...batchSettings, settings: { ...nextPut.request.body, urgentTags: ['draft'] } });
    await fixture.whenStable();
    expect(component.tagsDraft()).toBe('draft');
    expect(component.saved()).toBe(true);
    expect(fixture.nativeElement.textContent).not.toContain('Confirmed value');
    http.verify();
  });

  it('shows field validation from a 400 response', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchSettingsComponent);
    fixture.componentRef.setInput('project', 'Demo');
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/batch-gate').flush(batchSettings);
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush({ ...redHalvingState,
      dailySummary: { phaseMinutes: {
        reviewToPreCheck: { p50: 8, p90: 12, cards: 4 },
        formationWait: { p50: 22, p90: 34, cards: 4 },
        batchRun: { p50: 10, p90: 20, cards: 4 },
        publish: { p50: 5, p90: 7, cards: 4 },
      }, diagnosticRerunShare: .25,
      preCheckYield: { runs: 3, red: 0, cardsKeptOut: 0, costMinutes: 158 } },
    });
    await fixture.whenStable();
    const component = fixture.componentInstance;
    component.update('maximumSize', 9);
    component.save();
    const put = http.expectOne({ method: 'PUT', url: '/api/projects/Demo/batch-gate' });
    expect(put.request.body.maximumSize).toBe(9);
    component.update('maximumSize', 6);
    component.updateTags('Keep this draft, ');
    put.flush({ error: 'Maximum exceeds limit', field: 'maximumSize' }, { status: 400, statusText: 'Bad Request' });
    await fixture.whenStable();
    expect(component.settings()?.maximumSize).toBe(6);
    expect(component.tagsDraft()).toBe('Keep this draft, ');
    expect(component.saved()).toBe(false);
    expect(fixture.nativeElement.querySelector('[name="maximumSize"]').getAttribute('aria-invalid')).toBe('true');
    expect(fixture.nativeElement.textContent).toContain('Maximum exceeds limit');
    expect(fixture.nativeElement.querySelector('[data-testid="batch-phase-metrics"]')?.textContent).toContain('22.0 min');
    expect(fixture.nativeElement.querySelector('[data-testid="batch-pre-check-yield"]')?.textContent)
      .toContain('Pre-check yield is 0 today.');
    http.verify();
  });

  it('says when the configured advisor cannot run on this server', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchSettingsComponent);
    fixture.componentRef.setInput('project', 'Demo');
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/batch-gate').flush({
      ...batchSettings,
      advisorEffective: { effectiveMode: 'off', carrier: 'none', reason: 'The networked profile does not start the advisor CLI.' },
    });
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush(redHalvingState);
    await fixture.whenStable();
    const note = fixture.nativeElement.querySelector('[data-testid="batch-settings-advisor-off"]');
    expect(note?.textContent).toContain('Advisor is off on this server.');
    expect(note?.textContent).toContain('The networked profile does not start the advisor CLI.');
    http.verify();
  });

  it('shows no advisor note when the host carries the advisor', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchSettingsComponent);
    fixture.componentRef.setInput('project', 'Demo');
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/batch-gate').flush({
      ...batchSettings,
      advisorEffective: { effectiveMode: 'enforce', carrier: 'engine', reason: null },
    });
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush(redHalvingState);
    await fixture.whenStable();
    expect(fixture.nativeElement.querySelector('[data-testid="batch-settings-advisor-off"]')).toBeNull();
    http.verify();
  });

  it('defaults the scope to code when the gate is enabled on documentation scope', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchSettingsComponent);
    fixture.componentRef.setInput('project', 'Demo');
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/batch-gate').flush({ ...batchSettings, settings: { ...batchSettings.settings, enabled: false, scope: 'documentation' } });
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush(redHalvingState);
    await fixture.whenStable();
    fixture.componentInstance.setEnabled(true);
    await fixture.whenStable();
    expect(fixture.componentInstance.settings()?.scope).toBe('code');
    expect(fixture.nativeElement.querySelector('[data-testid="batch-settings-scope-defaulted"]')?.textContent).toContain('Scope set to Code.');
    fixture.componentInstance.setScope('documentation');
    await fixture.whenStable();
    expect(fixture.componentInstance.settings()?.scope).toBe('documentation');
    expect(fixture.nativeElement.querySelector('[data-testid="batch-settings-scope-defaulted"]')).toBeNull();
    http.verify();
  });

  it('keeps an explicit documentation scope when the gate is already enabled', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchSettingsComponent);
    fixture.componentRef.setInput('project', 'Demo');
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/batch-gate').flush({ ...batchSettings, settings: { ...batchSettings.settings, enabled: true, scope: 'documentation' } });
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush(redHalvingState);
    await fixture.whenStable();
    fixture.componentInstance.setEnabled(true);
    expect(fixture.componentInstance.settings()?.scope).toBe('documentation');
    expect(fixture.componentInstance.scopeDefaulted()).toBe(false);
    http.verify();
  });

  it('shows calibration and stacking and saves their edits', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchSettingsComponent);
    fixture.componentRef.setInput('project', 'Demo');
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/batch-gate').flush({ ...batchSettings, settings: { ...batchSettings.settings, calibration: 'legacy', stacking: '1' } });
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush(redHalvingState);
    await fixture.whenStable();
    await fixture.whenStable();
    const element: HTMLElement = fixture.nativeElement;
    expect(element.querySelector<HTMLSelectElement>('[data-testid="batch-settings-calibration"]')?.value).toBe('legacy');
    expect(element.querySelector<HTMLSelectElement>('[data-testid="batch-settings-stacking"]')?.value).toBe('1');
    fixture.componentInstance.update('calibration', 'empirical');
    fixture.componentInstance.update('stacking', 'off');
    fixture.componentInstance.save();
    const put = http.expectOne('/api/projects/Demo/batch-gate');
    expect(put.request.body.calibration).toBe('empirical');
    expect(put.request.body.stacking).toBe('off');
    put.flush({ ...batchSettings });
    http.verify();
  });

  it('applies the backend calibration and stacking defaults when the server omits them', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchSettingsComponent);
    fixture.componentRef.setInput('project', 'Demo');
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    const older: Partial<typeof batchSettings.settings> = { ...batchSettings.settings };
    delete older.calibration;
    delete older.stacking;
    http.expectOne('/api/projects/Demo/batch-gate').flush({ ...batchSettings, settings: older });
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush(redHalvingState);
    await fixture.whenStable();
    expect(fixture.componentInstance.settings()?.calibration).toBe('empirical');
    expect(fixture.componentInstance.settings()?.stacking).toBe('off');
    http.verify();
  });
});
