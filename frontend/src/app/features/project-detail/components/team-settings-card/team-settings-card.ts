import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { map } from 'rxjs';
import { withRouteSegment } from '../../../../core/navigation/url-hash.util';
import { lookHref } from '../../../../domain/team/team-presentation';
import { nextRunText, roundSettings, type RoundSettings } from '../../../../models/morning-round-settings.model';
import { NowTickService } from '../../../../services/now-tick.service';

/** The card "Team" of the general settings: the ways to the pages of the team, and whether the morning round runs by itself. For the Owner. */
@Component({
  selector: 'app-team-settings-card',
  imports: [SettingGroupComponent, StudioIconComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './team-settings-card.html',
  styleUrl: './team-settings-card.scss',
})
export class TeamSettingsCardComponent {
  private readonly http = inject(HttpClient);
  private readonly now = inject(NowTickService).now;

  readonly projectName = input.required<string>();
  readonly projectId = input.required<string>();

  private readonly settings = rxResource({
    params: () => this.projectName(),
    stream: ({ params }) => this.http.get<RoundSettings>(`/api/projects/${encodeURIComponent(params)}/morning-round/settings`).pipe(map(roundSettings)),
  });
  protected readonly state = computed(() => {
    if (this.settings.status() === 'error') {
      const error = this.settings.error();
      return error instanceof HttpErrorResponse && error.status === 404 ? 'Not available in this version' : 'The schedule could not be read';
    }
    if (!this.settings.hasValue()) return 'Loading';
    const settings = this.settings.value();
    if (!settings.enabled) return 'Off';
    const next = nextRunText(settings, new Date(this.now()));
    return next ? `On, next run ${next}` : 'On';
  });
  /** The address names the project, so the page opens with this one. */
  protected readonly href = computed(() => withRouteSegment(window.location.hash, `/apps/morning-round/${encodeURIComponent(this.projectId())}/setup`));
  protected readonly lookHref = computed(() => lookHref(this.projectId()));
}
