import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it } from 'vitest';
import { betaNotReadyFixture, betaReleaseFixture } from '../../testing/beta-release-fixtures';
import type { BetaReleaseView } from '../../state/beta-release.model';
import { ProjectBetaReleaseComponent } from './project-beta-release';

const VIEW = '/api/projects/Website/deploy/beta-release';

function render(answer: BetaReleaseView | null) {
  TestBed.configureTestingModule({
    imports: [ProjectBetaReleaseComponent],
    providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
  });
  const fixture = TestBed.createComponent(ProjectBetaReleaseComponent);
  fixture.componentRef.setInput('project', 'Website');
  fixture.componentRef.setInput('now', 1);
  fixture.detectChanges();
  const http = TestBed.inject(HttpTestingController);
  const show = (value: BetaReleaseView | null) => {
    http.expectOne({ method: 'GET', url: VIEW }).flush(value, value ? {} : { status: 204, statusText: 'No Content' });
    fixture.detectChanges();
  };
  show(answer);
  const host: HTMLElement = fixture.nativeElement;
  return { fixture, http, host, show, find: (id: string) => host.querySelector<HTMLElement>(`[data-testid="${id}"]`) };
}

describe('ProjectBetaReleaseComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('releases the version the Owner sees and tells the area', () => {
    const { fixture, http, find, show } = render(betaReleaseFixture());
    let released = 0;
    fixture.componentInstance.released.subscribe(() => released++);
    expect(find('beta-release-state')?.textContent).toContain('Ready for Master');
    expect(find('beta-release-missing')).toBeNull();
    find('beta-release-button')!.click();
    fixture.detectChanges();
    expect(find('beta-release-button')).toHaveProperty('disabled', true);
    const request = http.expectOne({ method: 'POST', url: VIEW });
    expect(request.request.body).toEqual({ releaseId: 'rel-2' });
    request.flush({});
    show(betaReleaseFixture({ state: 'releasing', canRelease: false }));
    expect(released).toBe(1);
    expect(find('beta-release-state')?.textContent).toContain('Going to Master');
    expect(find('beta-release-button')).toBeNull();
  });

  it('hides both buttons from a person without the right', () => {
    const { host, find } = render(betaReleaseFixture({ canRelease: false, canHold: false }));
    expect(find('beta-release-state')?.textContent).toContain('Ready for Master');
    expect(host.querySelector('button')).toBeNull();
  });

  it('lists every missing condition instead of the button', () => {
    const { host, find } = render(betaNotReadyFixture());
    expect([...host.querySelectorAll('li')].map(item => item.textContent)).toEqual([
      'A full check of this commit is red: batch gate.',
      'A full check of this commit is still running: post-merge run.',
      'No full check of this commit is green.',
    ]);
    expect(find('beta-release-button')).toBeNull();
    expect(find('beta-release-state')?.textContent).toContain('Not ready');
  });

  it('shows the hold, removes it and sends no other setting', () => {
    const { fixture, http, find, show } = render(betaReleaseFixture({ held: true, canRelease: false }));
    expect(find('beta-release-held')?.textContent).toBe('Releases are on hold');
    expect(find('beta-release-state')?.textContent).toContain('On hold');
    find('beta-release-hold')!.click();
    const request = http.expectOne({ method: 'PUT', url: '/api/projects/Website/deploy/settings' });
    expect(request.request.body).toEqual({ holdAutomatic: false });
    request.flush({});
    show(betaReleaseFixture());
    fixture.detectChanges();
    expect(find('beta-release-held')).toBeNull();
    expect(find('beta-release-hold')?.textContent).toBe('Hold releases');
  });

  it('shows the answer of the release manager with its reason and record', () => {
    const { find } = render(betaReleaseFixture({ releaseBy: 'release-manager', decision: {
      id: 'dec 1', status: 'wait', reason: 'The login change has an open report.', decidedBy: 'Release manager Riley', atUtc: '2026-10-19T08:00:00Z',
    } }));
    const answer = find('beta-release-answer')!;
    expect(answer.textContent).toContain('Wait');
    expect(answer.textContent).toContain('Release manager Riley');
    expect(answer.textContent).toContain('The login change has an open report.');
    expect(answer.querySelector('a')?.getAttribute('href')).toBe('#/decisions/dec%201');
  });

  it('names a refused release and reads the state again', () => {
    const { fixture, http, find, show } = render(betaReleaseFixture());
    find('beta-release-button')!.click();
    http.expectOne({ method: 'POST', url: VIEW }).flush({ error: 'The Beta runs another version now.' }, { status: 409, statusText: 'Conflict' });
    show(betaNotReadyFixture());
    fixture.detectChanges();
    expect(find('beta-release-error')?.textContent).toContain('The Beta runs another version now.');
  });

  it('renders nothing for a project without a Beta and a Master', () => {
    const { host } = render(null);
    expect(host.textContent?.trim()).toBe('');
  });
});
