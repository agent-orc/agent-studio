import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { StudioTabStateService } from '../../../../core/navigation/studio-tab-state.service';
import { DossierGoalLinksComponent } from './dossier-goal-links';

describe('DossierGoalLinksComponent', () => {
  const open = vi.fn();
  function setup(goals: string[]) {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: StudioTabStateService, useValue: { open } }] });
    const fixture = TestBed.createComponent(DossierGoalLinksComponent);
    fixture.componentRef.setInput('projectName', 'Demo Project');
    fixture.componentRef.setInput('goals', goals);
    fixture.detectChanges();
    return { fixture, http: TestBed.inject(HttpTestingController), host: fixture.nativeElement as HTMLElement };
  }
  beforeEach(() => open.mockReset());

  it('renders nothing and fetches nothing without goals', () => {
    const { http, host } = setup([]);
    http.expectNone('/api/projects/Demo%20Project/goals');
    expect(host.querySelector('[data-testid="dossier-goal-links"]')).toBeNull();
    http.verify();
  });

  it('shows keys with titles and opens the Goals page', async () => {
    const { fixture, http, host } = setup(['AGT-G1', 'AGT-G7']);
    http.expectOne('/api/projects/Demo%20Project/goals').flush({ items: [{ key: 'AGT-G1', title: 'The software is secure' }] });
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="dossier-goal-AGT-G1"]')?.textContent).toContain('The software is secure');
    expect(host.querySelector('[data-testid="dossier-goal-AGT-G7"]')?.textContent?.trim()).toBe('AGT-G7');
    (host.querySelector('[data-testid="dossier-goal-AGT-G1"]') as HTMLButtonElement).click();
    expect(open).toHaveBeenCalledWith({ kind: 'team', teamMemberId: 'goals:Demo Project' });
    http.verify();
  });

  it('keeps the keys when the goal list fails', async () => {
    const { fixture, http, host } = setup(['AGT-G1']);
    http.expectOne('/api/projects/Demo%20Project/goals').flush({}, { status: 500, statusText: 'Server Error' });
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="dossier-goal-AGT-G1"]')?.textContent?.trim()).toBe('AGT-G1');
    http.verify();
  });

  it('reloads titles when a key without a title appears and not for known keys', async () => {
    const { fixture, http, host } = setup(['AGT-G1']);
    http.expectOne('/api/projects/Demo%20Project/goals').flush({ items: [{ key: 'AGT-G1', title: 'The software is secure' }] });
    await fixture.whenStable();
    fixture.componentRef.setInput('goals', ['AGT-G1', 'AGT-G9']);
    await fixture.whenStable();
    http.expectOne('/api/projects/Demo%20Project/goals').flush({ items: [
      { key: 'AGT-G1', title: 'The software is secure' }, { key: 'AGT-G9', title: 'Deploys are boring' }] });
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="dossier-goal-AGT-G9"]')?.textContent).toContain('Deploys are boring');
    fixture.componentRef.setInput('goals', ['AGT-G9']);
    await fixture.whenStable();
    http.expectNone('/api/projects/Demo%20Project/goals');
    http.verify();
  });

  it('asks once for a key the goal list does not contain', async () => {
    const { fixture, http, host } = setup(['AGT-G1']);
    http.expectOne('/api/projects/Demo%20Project/goals').flush({ items: [] });
    await fixture.whenStable();
    fixture.componentRef.setInput('goals', ['AGT-G1']);
    await fixture.whenStable();
    http.expectNone('/api/projects/Demo%20Project/goals');
    expect(host.querySelector('[data-testid="dossier-goal-AGT-G1"]')?.textContent?.trim()).toBe('AGT-G1');
    http.verify();
  });
});
