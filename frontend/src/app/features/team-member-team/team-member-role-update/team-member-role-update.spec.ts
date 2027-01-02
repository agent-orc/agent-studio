import { TestBed } from '@angular/core/testing';
import { TeamMemberRoleUpdateComponent } from './team-member-role-update';

describe('TeamMemberRoleUpdateComponent', () => {
  it('lists what an adoptable revision asks for, above the history', () => {
    const fixture = TestBed.createComponent(TeamMemberRoleUpdateComponent);
    fixture.componentRef.setInput('revision', '2026.12.6');
    fixture.detectChanges();
    const host = fixture.nativeElement as HTMLElement;
    expect(host.querySelector('section')).toBeNull();
    expect(host.textContent).toContain('Revision history');

    fixture.componentRef.setInput('fields', [{ field: 'budget.tokensPerWeek', from: 40_000, to: 60_000 }]);
    fixture.detectChanges();
    expect(host.querySelector('h2')?.textContent).toBe('Revision 2026.12.6 waits for your decision');
    expect(Array.from(host.querySelectorAll('section li'), row => row.textContent))
      .toEqual(['Asks for a higher weekly budget: 40,000 to 60,000 tokens']);

    fixture.componentRef.setInput('revision', null);
    fixture.detectChanges();
    expect(host.querySelector('section')).toBeNull();
  });
});
