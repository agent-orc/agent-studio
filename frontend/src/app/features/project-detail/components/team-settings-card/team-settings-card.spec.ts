import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { TeamSettingsCardComponent } from './team-settings-card';

const SETTINGS = { enabled: true, days: 'working', start: '07:00', tokenLimit: 200_000, tokensUsedToday: 0, nextRunUtc: null as string | null };

/** The row with one answer of the server; a number is a status without a body. */
async function row(answer: object | number, page = 'morning-round'): Promise<HTMLAnchorElement> {
  TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
  const fixture = TestBed.createComponent(TeamSettingsCardComponent);
  fixture.componentRef.setInput('projectName', 'Agent Studio');
  fixture.componentRef.setInput('projectId', 'P-1');
  fixture.detectChanges();
  const request = TestBed.inject(HttpTestingController).expectOne('/api/projects/Agent%20Studio/morning-round/settings');
  if (typeof answer === 'number') request.flush(null, { status: answer, statusText: 'Error' });
  else request.flush(answer);
  await fixture.whenStable();
  fixture.detectChanges();
  return (fixture.nativeElement as HTMLElement).querySelector<HTMLAnchorElement>(`[data-testid="project-settings-${page}"]`)!;
}

describe('TeamSettingsCardComponent', () => {
  it('says when the round runs next and leads to its page for this project', async () => {
    const tomorrow = new Date();
    tomorrow.setDate(tomorrow.getDate() + 1);
    tomorrow.setHours(7, 0, 0, 0);
    const link = await row({ ...SETTINGS, nextRunUtc: tomorrow.toISOString() });
    expect(link.textContent).toContain('On, next run tomorrow, 07:00');
    expect(link.getAttribute('href')).toContain('/apps/morning-round/P-1/setup');
  });

  it('leads to look and voice of this project', async () => {
    const link = await row(SETTINGS, 'look-and-voice');
    expect(link.textContent).toContain('Look and voice');
    expect(link.getAttribute('href')).toContain('/apps/look-and-voice/P-1');
  });

  it.each([
    [{ ...SETTINGS, enabled: false }, 'Off'], [SETTINGS, 'On'], [404, 'Not available in this version'],
    [500, 'The schedule could not be read'], [[], 'The schedule could not be read'],
  ])('puts the answer %j into words', async (answer, words) => {
    expect((await row(answer)).querySelector('.row__state')?.textContent).toBe(words);
  });
});
