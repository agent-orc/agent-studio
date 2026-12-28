import { HttpErrorResponse } from '@angular/common/http';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { TeamArchivedGoal } from '../../../models/team-brief';
import { MobileRouteService } from '../../../services/mobile-route.service';
import { TeamBriefService } from '../../../services/team-brief.service';
import { TeamArchiveComponent } from './team-archive';

const year = new Date().getFullYear();
const goals: TeamArchivedGoal[] = [
  { project: 'PROJ-001', key: 'FIX-G7', title: 'The old tool is gone', state: 'closed', by: 'Quinn', at: `${year}-03-20T09:00:00Z` },
  { project: 'PROJ-001', key: 'FIX-G5', title: 'The backups run', state: 'achieved', by: 'Noah', at: `${year}-03-10T09:00:00Z` },
  { project: 'PROJ-001', key: 'FIX-G6', title: 'A second office', state: 'dropped' },
];

describe('TeamArchiveComponent (AGT-5558)', () => {
  const up = vi.fn();

  async function render(archive: () => Promise<readonly TeamArchivedGoal[]>): Promise<HTMLElement> {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(),
      { provide: MobileRouteService, useValue: { open: vi.fn(), up } }, { provide: TeamBriefService, useValue: { archive } }] });
    const fixture = TestBed.createComponent(TeamArchiveComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    return fixture.nativeElement as HTMLElement;
  }

  it('lists achieved, closed and dropped goals with result, person and date', async () => {
    const host = await render(() => Promise.resolve(goals));
    const rows = [...host.querySelectorAll('[data-testid="team-archived-goal"]')];
    expect(rows.map(row => row.querySelector('h3')!.textContent)).toEqual(['The old tool is gone', 'The backups run', 'A second office']);
    expect(rows.map(row => row.querySelector('p')!.textContent)).toEqual(['Quinn · 20 March', 'Noah · 10 March', '']);
    expect(rows.map(row => row.querySelector('app-status-indicator')!.textContent!.trim())).toEqual(['Closed', 'Reached', 'Given up']);
    expect(rows[0].querySelector('a')!.getAttribute('href')).toBe('#/m/team/goal/PROJ-001/FIX-G7');
    host.querySelector<HTMLButtonElement>('[data-testid="mobile-page-back"]')!.click();
    expect(up).toHaveBeenCalledWith(['goals']);
  });

  it('says that the archive is empty, and that it could not be read', async () => {
    expect((await render(() => Promise.resolve([]))).textContent).toContain('No goal is in the archive yet.');
    TestBed.resetTestingModule();
    const failed = await render(() => Promise.reject(new HttpErrorResponse({ status: 404 })));
    expect(failed.querySelector('[data-testid="mobile-state-error"]')).not.toBeNull();
  });
});
