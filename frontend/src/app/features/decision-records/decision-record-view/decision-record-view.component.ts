import { DatePipe, TitleCasePipe } from '@angular/common';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, effect, inject, input, signal } from '@angular/core';
import { decisionChoice, decisionRecordUrl, type DecisionRecord } from '../decision-record';

@Component({
  selector: 'app-decision-record-view',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, TitleCasePipe],
  templateUrl: './decision-record-view.component.html',
  styleUrl: './decision-record-view.component.scss',
})
export class DecisionRecordViewComponent {
  private readonly http = inject(HttpClient);
  readonly id = input.required<string>();
  readonly record = signal<DecisionRecord | null>(null);
  readonly error = signal('');
  protected readonly choice = decisionChoice;

  constructor() {
    effect(onCleanup => {
      const url = decisionRecordUrl(this.id());
      this.record.set(null);
      this.error.set('');
      const request = this.http.get<DecisionRecord>(url).subscribe({
        next: value => this.record.set(value),
        error: (error: HttpErrorResponse) => this.error.set(error.status === 404
          ? 'Decision record is unavailable.' : 'The decision record could not be loaded.'),
      });
      onCleanup(() => request.unsubscribe());
    });
  }
}
