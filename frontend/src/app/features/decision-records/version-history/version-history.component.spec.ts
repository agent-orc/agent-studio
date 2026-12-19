import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { VersionHistory } from '../decision-record';
import { VersionHistoryComponent } from './version-history.component';

const history: VersionHistory = {
  kind: 'skill', id: 'skill:.agents/skills/operator/SKILL.md', current: 'b'.repeat(40),
  entries: [
    {
      version: 'b'.repeat(40), number: 2, atUtc: '2026-12-12T10:00:00Z',
      change: {
        decisionId: 'DEC-INST-7', kind: 'change', question: 'Change skill skill:.agents/skills/operator/SKILL.md',
        atUtc: '2026-12-12T10:05:00Z', actorKind: 'outside-studio', actor: 'commit:Grace Hopper',
        reason: 'Changed outside the Studio by a commit of Grace Hopper.', projectId: null,
        effect: { state: 'closed', outcome: 'better', afterEndUtc: '2026-12-26T10:05:00Z', afterRuns: 24 },
        change: {
          objectKind: 'skill', objectId: 'skill:.agents/skills/operator/SKILL.md', beforeVersion: 'a'.repeat(40),
          afterVersion: 'b'.repeat(40), actorKind: 'outside-studio', actor: 'commit:Grace Hopper',
          diff: { fields: [], linesAdded: 3, linesRemoved: 1 }, commitAuthor: 'Grace Hopper',
        },
      },
    },
    { version: 'a'.repeat(40), number: 1, atUtc: '2026-12-01T10:00:00Z', change: null },
  ],
};

describe('VersionHistoryComponent', () => {
  function setup() {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(VersionHistoryComponent);
    fixture.componentRef.setInput('kind', 'skill');
    fixture.componentRef.setInput('objectId', 'skill:.agents/skills/operator/SKILL.md');
    fixture.detectChanges();
    return { fixture, http: TestBed.inject(HttpTestingController), host: fixture.nativeElement as HTMLElement };
  }

  it('lists versions newest first with actor, commit author and short diff of each change record', async () => {
    const { fixture, http, host } = setup();
    http.expectOne('/api/versions/history/skill/skill%3A.agents/skills/operator/SKILL.md').flush(history);
    await fixture.whenStable();

    const rows = [...host.querySelectorAll('[data-testid="version-history-entry"]')];
    expect(rows).toHaveLength(2);
    expect(rows[0].textContent).toContain('v2 · 12.12.');
    expect(rows[0].textContent).toContain('Current');
    expect(rows[0].textContent).toContain('Outside the Studio · commit by Grace Hopper');
    expect(rows[0].textContent).toContain('+3 −1 lines');
    expect(rows[0].querySelector('[data-testid="version-history-effect"]')?.textContent).toContain('Effect: Better');
    expect(rows[1].querySelector('[data-testid="version-history-effect"]')).toBeNull();
    expect(rows[0].querySelector('a')?.getAttribute('href')).toBe('#/decisions/DEC-INST-7');
    expect(rows[1].textContent).toContain('No change record');
    http.verify();
  });

  it('marks only the newest row of a version made current again by a reset', async () => {
    const { fixture, http, host } = setup();
    const [changed, first] = history.entries;
    const reset = { ...changed.change!, decisionId: 'DEC-INST-8', atUtc: '2026-12-13T10:00:00Z' };
    http.expectOne(() => true).flush({
      ...history, current: first.version,
      entries: [{ version: first.version, number: null, atUtc: reset.atUtc, change: reset }, changed, first],
    });
    await fixture.whenStable();

    const rows = [...host.querySelectorAll('[data-testid="version-history-entry"]')];
    expect(rows.map(row => row.textContent?.includes('Current'))).toEqual([true, false, false]);
    http.verify();
  });

  it('shows an empty history for an answer without entries and a message when loading fails', async () => {
    const { fixture, http, host } = setup();
    http.expectOne(() => true).flush({});
    await fixture.whenStable();
    expect(host.textContent).toContain('No versions recorded yet.');

    fixture.componentRef.setInput('refresh', 1);
    fixture.detectChanges();
    http.expectOne(() => true).flush({}, { status: 500, statusText: 'Server Error' });
    await fixture.whenStable();
    expect(host.querySelector('[role="status"]')?.textContent).toContain('could not be loaded');
    http.verify();
  });
});
