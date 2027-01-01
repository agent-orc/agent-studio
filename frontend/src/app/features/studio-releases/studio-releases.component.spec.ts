import { TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import { expect, it, vi } from 'vitest';
import { StudioReleasesComponent } from './studio-releases.component';
import { StudioReleasesService, type StudioReleasesView } from './services/studio-releases.service';

it('clears the running release on a lost connection and shows the new version on the next poll', () => {
  vi.useFakeTimers();
  try {
    const snapshot = (revision: string): StudioReleasesView => ({
      project: 'Studio', runningRevision: revision, computedAtUtc: '2026-11-27T12:00:00Z', detail: null,
      pending: [], releases: [{ occurrenceId: revision, revision, atUtc: '2026-11-27T11:00:00Z',
        observed: true, running: true, cards: [] }],
    });
    const view = vi.fn()
      .mockReturnValueOnce(of(snapshot('before')))
      .mockReturnValueOnce(throwError(() => new Error('offline')))
      .mockReturnValueOnce(of(snapshot('after')));
    TestBed.configureTestingModule({ providers: [{ provide: StudioReleasesService, useValue: { view } }] });
    const fixture = TestBed.createComponent(StudioReleasesComponent);
    fixture.componentRef.setInput('project', 'Studio');
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    vi.advanceTimersByTime(0);
    fixture.detectChanges();
    expect(host.querySelector('[data-occurrence-id="before"]')?.textContent).toContain('Running');
    vi.advanceTimersByTime(30_000);
    fixture.detectChanges();
    expect(host.querySelector('[data-occurrence-id]')).toBeNull();
    expect(host.textContent).toContain('Retrying in 30 seconds.');
    vi.advanceTimersByTime(30_000);
    fixture.detectChanges();
    expect(host.querySelector('[data-occurrence-id="after"]')?.textContent).toContain('Running');
    expect(host.textContent).not.toContain('Retrying');
  } finally {
    vi.useRealTimers();
  }
});

it('renders a pending card with missing integration time and the running deployment', async () => {
  const data: StudioReleasesView = {
    project: 'Studio', runningRevision: 'a'.repeat(40), computedAtUtc: '2026-11-27T12:00:00Z', detail: null,
    pending: [{ key: 'WEB-1', title: 'Fix navigation', type: 'bug', href: '#/tasks/WEB-1', integratedAtUtc: null }],
    releases: [{ occurrenceId: 'deploy-1', revision: 'a'.repeat(40), atUtc: '2026-11-27T11:00:00Z',
      observed: true, running: true, cards: [] }],
  };
  const view = vi.fn(() => of(data));
  TestBed.configureTestingModule({
    imports: [StudioReleasesComponent],
    providers: [{ provide: StudioReleasesService, useValue: { view } }],
  });
  const fixture = TestBed.createComponent(StudioReleasesComponent);
  fixture.componentRef.setInput('project', 'Studio');
  fixture.detectChanges();
  const host: HTMLElement = fixture.nativeElement;
  await vi.waitFor(() => {
    fixture.detectChanges();
    expect(host.querySelector('[data-testid="studio-release-pending"] time')?.textContent)
      .toBe('Integration time unavailable');
  });
  expect(view).toHaveBeenCalledWith('Studio');
  expect(host.querySelector('a')?.getAttribute('href')).toBe('#/tasks/WEB-1');
  const entry = host.querySelector('[data-occurrence-id="deploy-1"]');
  expect(entry?.textContent).toContain('Running');
  expect(entry?.querySelector('time')?.dateTime).toBe(data.releases[0].atUtc);
});
