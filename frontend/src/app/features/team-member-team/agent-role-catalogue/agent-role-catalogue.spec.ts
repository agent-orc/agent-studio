import { TestBed } from '@angular/core/testing';
import type { RegistryProjectSummary } from '../../../models/task.model';
import type { TeamMemberEntry, TeamMemberInstance } from '../team-member-team-view/team-member-team.model';
import { AgentRoleCatalogueComponent } from './agent-role-catalogue';

describe('AgentRoleCatalogueComponent', () => {
  it('offers active projects with room for an instance and emits the chosen place', () => {
    const fixture = TestBed.createComponent(AgentRoleCatalogueComponent);
    const role = { id: 'quality-lead', title: 'Quality lead', activation: null,
      descriptor: { places: ['project'], maxPerPlace: 1, charter: 'Watch delivered work.' } } as TeamMemberEntry;
    const occupied = { ...role, activation: { roleId: role.id, state: 'paused',
      place: { kind: 'project', id: 'agt' } } as TeamMemberInstance };
    const projects = [
      { id: 'agt', displayName: 'AGT', archived: false },
      { id: 'website', displayName: 'Website', archived: false },
      { id: 'archives', displayName: 'Archives', archived: true },
    ] as RegistryProjectSummary[];
    fixture.componentRef.setInput('roles', [role]);
    fixture.componentRef.setInput('entries', [occupied]);
    fixture.componentRef.setInput('projects', projects);
    fixture.componentRef.setInput('owner', true);
    fixture.componentRef.setInput('busy', false);
    const create = vi.fn();
    fixture.componentInstance.projectCreated.subscribe(create);
    fixture.detectChanges();

    const root: HTMLElement = fixture.nativeElement;
    const select = root.querySelector('select')!;
    expect(Array.from(select.options, option => option.value)).toEqual(['', 'website']);
    select.value = 'website';
    select.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    [...root.querySelectorAll('button')].find(button => button.textContent?.includes('Create project Team member'))!.click();
    expect(create).toHaveBeenCalledWith({ roleId: 'quality-lead', projectId: 'website' });
  });
});
