import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { TaskInfo } from '../../models/task.model';
import { TechnicalDetailsComponent } from './technical-details';

const CARD = { id: 'job-1', projectName: 'Release Control' } as TaskInfo;
const START = 'Implemented **option H3**. The migration';

describe('TechnicalDetailsComponent (AGT-5405)', () => {
  let fixture: ComponentFixture<TechnicalDetailsComponent>;
  let http: HttpTestingController;

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [TechnicalDetailsComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    fixture = TestBed.createComponent(TechnicalDetailsComponent);
    http = TestBed.inject(HttpTestingController);
  });
  afterEach(() => http.verify());

  const root = () => fixture.nativeElement as HTMLElement;
  const toggle = () => root().querySelector('button');
  const body = () => root().querySelector('[data-testid="technical-details-body"]');

  async function show(inputs: Record<string, unknown>): Promise<void> {
    for (const [name, value] of Object.entries(inputs)) fixture.componentRef.setInput(name, value);
    await fixture.whenStable();
  }

  async function click(): Promise<void> {
    toggle()!.click();
    await fixture.whenStable();
  }

  it('stays hidden when the page already shows the stored text', async () => {
    await show({ stored: ' Which path? ', shown: 'Which path?' });
    expect(toggle()).toBeNull();
    await show({ stored: null, shown: 'Which path?' });
    expect(toggle()).toBeNull();
    // An older server sends no plain text, so the page shows the stored one.
    await show({ stored: START, shown: undefined });
    expect(toggle()).toBeNull();
    await show({ code: 'integration-dead-end' });
    expect(toggle()).not.toBeNull();
  });

  it('opens the stored text without opening the card behind it', async () => {
    const outer = vi.fn();
    root().addEventListener('click', outer);
    await show({ stored: START, shown: 'Implemented option H3.', code: 'integration-dead-end' });
    expect(toggle()!.getAttribute('aria-expanded')).toBe('false');
    expect(body()).toBeNull();

    await click();
    expect(outer).not.toHaveBeenCalled();
    expect(toggle()!.getAttribute('aria-expanded')).toBe('true');
    expect(toggle()!.getAttribute('aria-controls')).toBe(body()!.id);
    expect(body()!.textContent).toContain('option H3');
    expect(body()!.textContent).toContain('integration-dead-end');

    await click();
    expect(body()).toBeNull();
  });

  it('reads the full park reason of a board card once and keeps its start when the read fails', async () => {
    const url = '/api/tasks/job-1/details/overview?project=Release%20Control';
    await show({ stored: START, shown: 'Implemented option H3.', card: CARD });
    await click();
    http.expectOne(url).flush('gone', { status: 503, statusText: 'Unavailable' });
    await fixture.whenStable();
    expect(body()!.textContent).toContain('The migration');

    await click();
    await click();
    http.expectOne(url).flush({ data: { parkedBlocker: { reason: START + ' guide covers the rollback.' } } });
    await fixture.whenStable();
    expect(body()!.textContent).toContain('guide covers the rollback');

    await click();
    await click();
    http.expectNone(url);
  });
});
