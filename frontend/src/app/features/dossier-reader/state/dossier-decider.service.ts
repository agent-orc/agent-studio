import { Injectable, computed, inject } from '@angular/core';
import { AuthSessionState } from '../../../services/auth.service';
import { PublicDemoModeService } from '../../../services/public-demo-mode.service';
import { DECISION_OWNER } from '../models/decision-state.model';

/**
 * Who answers the questions of a Dossier in this browser. The server decides
 * about the right (`project.docs.write`); a role without it gets no controls.
 */
@Injectable({ providedIn: 'root' })
export class DossierDeciderService {
  private readonly session = inject(AuthSessionState);
  private readonly demo = inject(PublicDemoModeService);

  readonly name = computed(() => this.session.status()?.user?.displayName?.trim() || DECISION_OWNER);
  readonly mayDecide = computed(() => {
    const status = this.session.status();
    return !this.demo.readOnly() && status?.profile !== 'public-demo-readonly'
      && !['viewer', 'contributor'].includes(status?.user?.role ?? '');
  });
}
