import { TestBed } from '@angular/core/testing';
import type { TeamMemberItem } from '../team-member-team-view/team-member-team.model';
import { TeamMemberCharterSummaryComponent } from './team-member-charter-summary';

describe('TeamMemberCharterSummaryComponent', () => {
  it('shows duties and the five latest environment proposals', () => {
    const fixture = TestBed.createComponent(TeamMemberCharterSummaryComponent);
    fixture.componentRef.setInput('platform', true);
    fixture.componentRef.setInput('charter', 'Report on cluster health.');
    fixture.componentRef.setInput('proposals', []);
    fixture.detectChanges();
    const host = fixture.nativeElement as HTMLElement;
    expect(host.textContent).toContain('No environment proposals yet.');
    const proposals: TeamMemberItem[] = Array.from({ length: 7 }, (_, index) => ({
      id: String(index), teamMemberId: 'platform', roleId: 'platform', kind: 'proposal',
      title: 'Proposal ' + index, body: 'Update the pinned version.', importance: 70, state: 'draft',
      createdAtUtc: new Date(Date.UTC(2026, 11, index + 1)).toISOString(),
      impact: 4, urgency: 3, confidence: 0.8, floor: 0,
      environmentPaths: index === 6 ? undefined : ['clusters/hosting/infrastructure/upgrade.yaml'],
    }));
    fixture.componentRef.setInput('proposals', proposals);
    fixture.detectChanges();
    expect(host.textContent).toContain('Report on cluster health.');
    expect(Array.from(host.querySelectorAll('.proposal-list > li > strong'), title => title.textContent))
      .toEqual(['Proposal 5', 'Proposal 4', 'Proposal 3', 'Proposal 2', 'Proposal 1']);
    const newest = host.querySelector('.proposal-list > li');
    fixture.componentRef.setInput('proposals', proposals.map(proposal =>
      proposal.id === '5' ? { ...proposal, state: 'accepted' } : proposal).reverse());
    fixture.detectChanges();
    expect(host.querySelector('.proposal-list > li')).toBe(newest);
    expect(newest?.textContent).toContain('Accepted');
  });
});
