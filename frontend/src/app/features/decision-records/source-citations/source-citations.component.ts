import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { toObservable, toSignal } from '@angular/core/rxjs-interop';
import { of, startWith, switchMap } from 'rxjs';
import { DecisionRecordsService } from '../../../services/decision-records.service';

@Component({
  selector: 'app-source-citations',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './source-citations.component.html',
  styleUrl: './source-citations.component.scss',
})
export class SourceCitationsComponent {
  readonly kind = input.required<'document' | 'rule' | 'note'>();
  readonly sourceKey = input.required<string>();
  readonly project = input<string | null>(null);

  private readonly service = inject(DecisionRecordsService);
  private readonly source = computed(() => ({
    kind: this.kind(), key: this.sourceKey(), project: this.project(),
  }));
  readonly decisions = toSignal(toObservable(this.source).pipe(
    switchMap(({ kind, key, project }) => key
      ? this.service.citing(kind, key, project).pipe(startWith(null))
      : of(null)),
  ));
}
