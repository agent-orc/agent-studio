import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, input, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { isGitFactsWarming, retryWhileWarming } from '../../../utils/git-facts-warming';
import { containScrollKeys } from '../../../utils/contain-scroll-keys';
import type { DecisionCommit } from '../decision-desk/decision-detail';
import { DecisionListCountComponent } from '../decision-list-count/decision-list-count';

/** The file names of one delivered commit. The commit's own file route loads the complete list on demand. */
@Component({
  selector: 'app-decision-commit-files',
  standalone: true,
  imports: [DecisionListCountComponent, DisclosureMarkerComponent],
  templateUrl: './decision-commit-files.html',
  styleUrl: './decision-commit-files.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionCommitFilesComponent {
  readonly item = input.required<DecisionCommit>();
  private readonly http = inject(HttpClient);
  private readonly lifetime = inject(DestroyRef);
  private readonly loaded = signal<readonly string[] | null>(null);
  readonly containScrollKeys = containScrollKeys;
  readonly open = signal(false);
  readonly loading = signal(false);
  readonly error = signal(false);
  readonly names = computed(() => this.loaded() ?? this.item().commit.files ?? []);
  readonly total = computed(() => this.loaded()?.length ?? this.item().fileCount ?? this.names().length);
  readonly summary = computed(() => {
    const total = this.total().toLocaleString('en-US');
    const shown = this.names().length;
    return shown < this.total() ? `${shown.toLocaleString('en-US')} of ${total} files`
      : this.total() === 1 ? '1 file' : `${total} files`;
  });

  load(): void {
    if (this.loading()) return;
    this.loading.set(true);
    this.error.set(false);
    this.http.get<{ files: { path: string }[] }>(this.item().files.href)
      .pipe(retryWhileWarming(), takeUntilDestroyed(this.lifetime)).subscribe({
        next: answer => {
          this.loading.set(false);
          // An answer that still warms, or an empty one for a commit with files, is not the complete list.
          if (isGitFactsWarming(answer) || !answer?.files?.length) this.error.set(true);
          else this.loaded.set(answer.files.map(file => file.path));
        },
        error: () => {
          this.loading.set(false);
          this.error.set(true);
        },
      });
  }
}
