import { TestBed } from '@angular/core/testing';
import { TeamMemberRoleHistoryComponent } from './team-member-role-history';

describe('TeamMemberRoleHistoryComponent', () => {
  it('shows revision, time and changed fields of a revision taken over by itself above the earlier events', () => {
    const fixture = TestBed.createComponent(TeamMemberRoleHistoryComponent);
    fixture.componentRef.setInput('history', [
      { at: '2026-11-19T08:00:00Z', action: 'probation-keep', state: 'active', descriptorRevision: '2026.12.5' },
      { at: '2026-11-20T08:00:00Z', actor: 'owner', action: 'activate', state: 'shadow', descriptorRevision: '2026.12.5' },
      { at: '2026-12-12T18:42:00Z', actor: 'studio', action: 'adopted', state: 'active', descriptorRevision: '2026.12.6',
        previousRevision: '2026.12.5', changedFields: ['charter', 'skills.quality-review.version'] },
    ]);
    fixture.detectChanges();
    const rows = Array.from((fixture.nativeElement as HTMLElement).querySelectorAll('li'));
    expect(rows[2].textContent).toContain('Probation keep');
    expect(rows[1].textContent).toContain('Activated');
    expect(rows[1].textContent).toContain('revision 2026.12.5');
    expect(rows[0].querySelector('strong')?.textContent).toBe('Took over revision 2026.12.6 by itself');
    expect(rows[0].querySelector('time')?.getAttribute('datetime')).toBe('2026-12-12T18:42:00Z');
    expect(rows[0].textContent).toContain('replaced 2026.12.5');
    expect(rows[0].textContent).toContain('Changed: charter, version of the skill quality-review');
  });
});
