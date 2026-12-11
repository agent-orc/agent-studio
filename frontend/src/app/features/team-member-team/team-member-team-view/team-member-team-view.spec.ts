import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { AuthService } from '../../../services/auth.service';
import { StudioTabStateService } from '../../studio-shell/services/studio-tab-state.service';
import { OrchestratorPanelStateService } from '../../orchestrator/state/orchestrator-panel-state.service';
import { TeamMemberTeamViewComponent } from './team-member-team-view';
import type { TeamMemberEntry } from './team-member-team.model';

describe('TeamMemberTeamViewComponent activation', () => {
  it('uses the current session for each activation until the server asks for another factor', async () => {
    TestBed.configureTestingModule({ providers: [
      provideHttpClient(), provideHttpClientTesting(),
      { provide: StudioTabStateService, useValue: {} },
      { provide: OrchestratorPanelStateService, useValue: {} },
    ] });
    const view = TestBed.createComponent(TeamMemberTeamViewComponent).componentInstance;
    const http = TestBed.inject(HttpTestingController);
    view.workspaceId.set('team');
    vi.spyOn(view, 'load').mockImplementation(() => undefined);
    const proof = TestBed.inject(AuthService).verifyStepUp({ code: '123456' });
    http.expectOne('/api/v1/studio/auth/step-up').flush({});
    await proof;
    view.verificationCompleted();
    for (const id of ['first', 'second', 'third']) {
      expect(view.showVerification()).toBe(false);
      view.change({ id } as TeamMemberEntry, 'activate');
      http.expectNone(request => request.url.includes('/auth/'));
      const activation = http.expectOne('/api/workspaces/team/team-members/' + id + '/activate');
      if (id === 'third') {
        activation.flush({ error: 'step-up-required' }, { status: 403, statusText: 'Forbidden' });
      } else activation.flush({});
      await Promise.resolve();
    }
    expect(view.showVerification()).toBe(true);
    expect(view.error()).toContain('Verify again');
    http.verify();
  });
});
