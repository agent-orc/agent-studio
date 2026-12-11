import { Directive, TemplateRef, inject } from '@angular/core';
import type { TeamMemberStatsWindow } from './team-member-team.model';

interface TeamMemberStatsContext {
  $implicit: TeamMemberStatsWindow;
}

@Directive({ selector: 'ng-template[appTeamMemberStats]', exportAs: 'appTeamMemberStats', standalone: true })
export class TeamMemberStatsTemplateDirective {
  readonly template = inject<TemplateRef<TeamMemberStatsContext>>(TemplateRef);

  static ngTemplateContextGuard(_directive: TeamMemberStatsTemplateDirective, _context: unknown): _context is TeamMemberStatsContext {
    return true;
  }
}
