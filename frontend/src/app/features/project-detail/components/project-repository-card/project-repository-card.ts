import { ChangeDetectionStrategy, Component, OnInit, computed, inject, input, signal } from '@angular/core';
import { AuthSessionState } from '../../../../services/auth.service';
import { HttpClient } from '@angular/common/http';
import type { Observable } from 'rxjs';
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

/**
 * AGT-3580 - the project setting the readiness remedies for repository
 * visibility and the integration branch open. Both values were settable only
 * by an HTTP call the readiness line spelled out, so the operator fell back to
 * a script. Each field carries `data-setting-key` so a remedy link focuses it.
 * AGT-4784 adds the human co-author named in every commit Studio writes.
 */
@Component({
  selector: 'app-project-repository-card',
  standalone: true,
  imports: [SegmentedControlComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './project-repository-card.html',
  styleUrl: './project-repository-card.scss',
})
export class ProjectRepositoryCardComponent implements OnInit {
  readonly projectName = input.required<string>();
  readonly pageSave = input(false);
  readonly disabled = input(false);

  private readonly http = inject(HttpClient);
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
  readonly saving = signal(false);
  readonly error = signal<string | null>(null);
  readonly notice = signal<string | null>(null);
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
    this.http.get<Record<string, ProjectRepositorySettings>>('/api/projects/settings').subscribe({
      next: all => {
        const project = all?.[this.projectName()];
        const visibility = project?.repositoryVisibility;
        this.visibility.set(visibility === 'private' || visibility === 'public' ? visibility : null);
        this.savedVisibility.set(this.visibility());
        this.branch.set(project?.integrationBranch ?? '');
        this.savedBranch.set(project?.integrationBranch ?? '');
        this.applyCoAuthor(project?.commitCoAuthor ?? null);
      },
    });
  }

  setVisibility(visibility: Visibility): void {
    if (this.disabled() || this.saving() || visibility === this.visibility()) return;
    const previous = this.visibility();
    this.visibility.set(visibility);
    if (this.pageSave()) return;
    this.persistVisibility(visibility, previous);
  }

  private persistVisibility(visibility: Visibility, previous: Visibility | null, next?: () => void): void {
    this.save(
      this.http.put<{ repositoryVisibility?: string | null }>(this.url('repository-visibility'), { visibility }),
      `Repository visibility is recorded as ${visibility}.`,
      () => this.visibility.set(previous),
      'Repository visibility could not be saved. The previous value is still active.',
      () => this.savedVisibility.set(visibility), next);
  }

  saveBranch(next?: () => void): void {
    const branch = this.branch().trim();
    if (this.saving() || branch === this.savedBranch()) return;
    this.save(
      this.http.put<ProjectRepositorySettings>(this.url('integration-branch'), { branch }),
      branch ? `Integration branch is set to ${branch}.` : 'Integration branch follows origin/HEAD again.',
      () => this.branch.set(this.savedBranch()),
      'Integration branch could not be saved. The previous branch is still active.',
      () => this.savedBranch.set(branch), next);
  }

  coAuthorUnchanged(): boolean {
    const saved = this.savedCoAuthor();
    return this.coAuthorName().trim() === (saved?.name ?? '') && this.coAuthorEmail().trim() === (saved?.email ?? '');
  }

  saveCoAuthor(next?: () => void): void {
    if (this.saving() || this.coAuthorLocked() || this.coAuthorUnchanged()) return;
    const body = { name: this.coAuthorName().trim(), email: this.coAuthorEmail().trim() };
    this.saving.set(true);
    this.error.set(null);
    this.notice.set(null);
    this.http.put<{ commitCoAuthor?: CommitCoAuthor | null }>(this.url('commit-co-author'), body).subscribe({
      next: response => {
        const saved = response?.commitCoAuthor ?? null;
        this.applyCoAuthor(saved);
        this.saving.set(false);
        this.notice.set(saved
          ? `New commits name ${saved.name} as co-author.`
          : 'New commits name no human co-author.');
        next?.();
      },
      error: (failure: { status?: number; error?: { error?: string } }) => {
        if (!this.pageSave()) this.applyCoAuthor(this.savedCoAuthor());
        this.saving.set(false);
        this.error.set(failure?.status === 403
          ? 'Only the Owner can change the human co-author. The previous value is still active.'
          : failure?.error?.error ?? 'The human co-author could not be saved. The previous value is still active.');
      },
    });
  }

  discard(): void {
    this.visibility.set(this.savedVisibility());
    this.branch.set(this.savedBranch());
    this.applyCoAuthor(this.savedCoAuthor());
    this.error.set(null);
    this.notice.set(null);
  }

  saveChanges(): void {
    if (this.saving()) return;
    const visibility = this.visibility();
    if (visibility && visibility !== this.savedVisibility()) {
      this.persistVisibility(visibility, this.savedVisibility(), () => this.saveChanges());
      return;
    }
    if (this.branch().trim() !== this.savedBranch()) {
      this.saveBranch(() => this.saveChanges());
      return;
    }
    if (!this.coAuthorLocked() && !this.coAuthorUnchanged()) this.saveCoAuthor();
  }

  private applyCoAuthor(coAuthor: CommitCoAuthor | null): void {
    this.savedCoAuthor.set(coAuthor);
    this.coAuthorName.set(coAuthor?.name ?? '');
    this.coAuthorEmail.set(coAuthor?.email ?? '');
  }

  private save(request: Observable<unknown>, done: string, rollback: () => void, failure: string,
    applied?: () => void, next?: () => void): void {
    this.saving.set(true);
    this.error.set(null);
    this.notice.set(null);
    request.subscribe({
      next: () => { applied?.(); this.saving.set(false); this.notice.set(`${done} Recheck readiness to confirm.`); next?.(); },
      error: (response: { error?: { error?: string } }) => { if (!this.pageSave()) rollback(); this.saving.set(false); this.error.set(response?.error?.error ?? failure); },
    });
  }

  private url(setting: string): string {
    return `/api/projects/${encodeURIComponent(this.projectName())}/${setting}`;
  }
}
