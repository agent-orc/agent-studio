import { NgComponentOutlet } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { catchError, from, map, of, switchMap, type Observable } from 'rxjs';
import { ROUND_OVERVIEW } from '../../../../core/navigation/round-overview.port';
import { AuthSessionState } from '../../../../services/auth.service';

/**
 * The morning round on the overview. It asks and loads nothing for a person
 * who is not the Owner, and shows nothing while the project has no round and
 * its round is switched off.
 */
@Component({
  selector: 'app-project-morning-round',
  imports: [NgComponentOutlet],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './project-morning-round.html',
  styleUrl: './project-morning-round.scss',
})
export class ProjectMorningRoundComponent {
  private readonly http = inject(HttpClient);
  private readonly auth = inject(AuthSessionState);
  private readonly load = inject(ROUND_OVERVIEW);

  readonly projectName = input.required<string>();
  readonly refreshGeneration = input(0);

  private readonly owner = computed(() => this.auth.status()?.profile === 'local' || this.auth.status()?.user?.role === 'owner');
  private readonly block = rxResource({
    params: () => this.load && this.owner() ? { load: this.load, project: this.projectName() } : undefined,
    stream: ({ params: { load, project } }) => this.hasRound(`/api/projects/${encodeURIComponent(project)}/morning-round`)
      .pipe(switchMap(shown => shown ? from(load()) : of(null))),
  });
  protected readonly component = computed(() => this.block.hasValue() ? this.block.value() : null);
  protected readonly inputs = computed(() => ({ projectName: this.projectName(), refreshGeneration: this.refreshGeneration() }));

  /** A route that fails counts as no: the rest of the overview stands without the round. */
  private hasRound(root: string): Observable<boolean> {
    const holds = (route: string, field: string) => this.http.get<Record<string, unknown> | null>(route)
      .pipe(map(answer => !!answer?.[field]), catchError(() => of(false)));
    return holds(root, 'date').pipe(switchMap(stored => stored ? of(true) : holds(`${root}/settings`, 'enabled')));
  }
}
