import { ProjectSettingsReads } from '../../../../services/project-settings-reads.service';
import { ChangeDetectionStrategy, Component, OnInit, computed, inject, input, signal } from '@angular/core';
import { AuthSessionState } from '../../../../services/auth.service';
import { HttpClient, type HttpErrorResponse } from '@angular/common/http';
import { catchError, concatMap, from, last, map, of, takeWhile, tap, type Observable } from 'rxjs';
import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';

type Visibility = 'private' | 'public';

interface CommitCoAuthor {
  name: string;
  email: string;
}

interface ProjectRepositorySettings {
  repositoryVisibility?: string | null;
  integrationBranch?: string | null;
  commitCoAuthor?: CommitCoAuthor | null;
}

/** The first refused write of a save, with the label its row carries. */
export interface RepositorySaveFailure {
  field: string;
  detail: string;
}

/**
 * AGT-3580 - the project setting the readiness remedies for repository
 * visibility and the integration branch open. Both values were settable only
 * by an HTTP call the readiness line spelled out, so the operator fell back to
 * a script. Each field carries `data-setting-key` so a remedy link focuses it.
 * AGT-4784 adds the human co-author named in every commit Studio writes.
 * The values are staged here; the save button of the repository topic writes them.
 */
@Component({
  selector: 'app-project-repository-card',
  standalone: true,
  imports: [SegmentedControlComponent, SettingGroupComponent, SettingRowComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './project-repository-card.html',
  styleUrl: './project-repository-card.scss',
})
export class ProjectRepositoryCardComponent implements OnInit {
  readonly projectName = input.required<string>();
  readonly disabled = input(false);
  readonly loadError = signal<string | null>(null);

  private readonly http = inject(HttpClient);
  private readonly settings = inject(ProjectSettingsReads);
  private readonly auth = inject(AuthSessionState);
  readonly coAuthorLocked = computed(() => {
    const status = this.auth.status();
    return status?.profile === 'public-demo-readonly' || (status?.profile === 'networked' && status.user?.role !== 'owner');
  });

  /** Null until recorded: Remote Review then treats the repository as public. */
  readonly visibility = signal<Visibility | null>(null);
  private readonly savedVisibility = signal<Visibility | null>(null);
  readonly branch = signal('');
  readonly savedBranch = signal('');
  readonly coAuthorName = signal('');
  readonly coAuthorEmail = signal('');
  readonly savedCoAuthor = signal<CommitCoAuthor | null>(null);
  readonly changes = computed(() => [
    ...(this.visibility() !== this.savedVisibility() ? ['Repository visibility'] : []),
    ...(this.branch().trim() !== this.savedBranch() ? ['Integration branch'] : []),
    ...(!this.coAuthorLocked() && !this.coAuthorUnchanged() ? ['Human co-author'] : []),
  ]);
  readonly visibilityOptions = [
    { value: 'private' as const, label: 'Private', tooltip: 'Remote Review clones with a read credential scoped to this repository.', testid: 'project-repository-visibility-private' },
    { value: 'public' as const, label: 'Public', tooltip: 'Remote Review clones without credentials.', testid: 'project-repository-visibility-public' },
  ];

  ngOnInit(): void {
    this.settings.read<ProjectRepositorySettings>(this.projectName()).subscribe({
      next: project => {
        const visibility = project?.repositoryVisibility;
        this.visibility.set(visibility === 'private' || visibility === 'public' ? visibility : null);
        this.savedVisibility.set(this.visibility());
        this.branch.set(project?.integrationBranch ?? '');
        this.savedBranch.set(project?.integrationBranch ?? '');
        this.applyCoAuthor(project?.commitCoAuthor ?? null);
      },
      error: (error: HttpErrorResponse) => this.loadError.set(failureDetail(error)),
    });
  }

  coAuthorUnchanged(): boolean {
    const saved = this.savedCoAuthor();
    return this.coAuthorName().trim() === (saved?.name ?? '') && this.coAuthorEmail().trim() === (saved?.email ?? '');
  }

  discard(): void {
    this.visibility.set(this.savedVisibility());
    this.branch.set(this.savedBranch());
    this.applyCoAuthor(this.savedCoAuthor());
  }

  /**
   * Writes the staged values one after the other. Emits null once all of them
   * are saved, or the first refused one; it and the later ones stay staged.
   */
  saveChanges(): Observable<RepositorySaveFailure | null> {
    const visibility = this.visibility();
    const branch = this.branch().trim();
    const coAuthor = { name: this.coAuthorName().trim(), email: this.coAuthorEmail().trim() };
    const writes: Record<string, () => Observable<unknown>> = {
      'Repository visibility': () => this.http.put(this.url('repository-visibility'), { visibility })
        .pipe(tap(() => this.savedVisibility.set(visibility))),
      'Integration branch': () => this.http.put(this.url('integration-branch'), { branch })
        .pipe(tap(() => { this.branch.set(branch); this.savedBranch.set(branch); })),
      'Human co-author': () => this.http.put<ProjectRepositorySettings>(this.url('commit-co-author'), coAuthor)
        .pipe(tap(saved => this.applyCoAuthor(saved?.commitCoAuthor ?? null))),
    };
    return from(this.changes()).pipe(
      concatMap(field => writes[field]().pipe(
        map(() => null),
        catchError((failure: HttpErrorResponse) => of({ field, detail: failureDetail(failure) })),
      )),
      takeWhile(failure => failure === null, true),
      last(null, null),
    );
  }

  private applyCoAuthor(coAuthor: CommitCoAuthor | null): void {
    this.savedCoAuthor.set(coAuthor);
    this.coAuthorName.set(coAuthor?.name ?? '');
    this.coAuthorEmail.set(coAuthor?.email ?? '');
  }

  private url(setting: string): string {
    return `/api/projects/${encodeURIComponent(this.projectName())}/${setting}`;
  }
}

function failureDetail(failure: HttpErrorResponse): string {
  if (failure.status === 403) return 'Only the Owner can change this setting.';
  const message = (failure.error as { error?: string } | null)?.error;
  if (message) return message;
  return failure.status === 0 ? 'Backend unreachable.' : `The server answered HTTP ${failure.status}.`;
}
