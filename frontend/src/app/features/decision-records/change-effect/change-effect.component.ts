import { DecimalPipe } from '@angular/common';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, effect, inject, input, signal } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import {
  changeEffectLabel, changeEffectTone, decisionRecordUrl, versionKindLabel,
  type ChangeEffect, type ChangeEffectFigure,
} from '../decision-record';

const movementLabels: Record<ChangeEffectFigure['movement'], string> = {
  'better': 'Better', 'worse': 'Worse', 'within-variation': 'Within variation', 'unknown': 'Not measurable',
};

const overlapLabels: Record<ChangeEffect['overlaps'][number]['kind'], string> = {
  change: 'Watched change', platform: 'Platform deploy', model: 'Model',
};

/**
 * AGT-4978: the effect of a watched change: the fixed figures of its affected area before and
 * after, the two windows, what else happened inside them, and the one outcome.
 */
@Component({
  selector: 'app-change-effect',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DecimalPipe, LoadingSurfaceComponent, StatusIndicatorComponent],
  templateUrl: './change-effect.component.html',
  styleUrl: './change-effect.component.scss',
})
export class ChangeEffectComponent {
  private readonly http = inject(HttpClient);
  readonly recordId = input.required<string>();
  protected readonly value = signal<ChangeEffect | null>(null);
  protected readonly error = signal<'missing' | 'failed' | null>(null);
  protected readonly label = changeEffectLabel;
  protected readonly tone = changeEffectTone;
  protected readonly kindLabel = versionKindLabel;

  constructor() {
    effect(onCleanup => {
      const url = decisionRecordUrl(this.recordId()) + '/effect';
      this.value.set(null);
      this.error.set(null);
      // POST measures an open window first when its stored measurement is older than an hour.
      const request = this.http.post<ChangeEffect>(url, null).subscribe({
        next: value => this.value.set({
          ...value, figures: value?.figures ?? [], overlaps: value?.overlaps ?? [],
        }),
        error: (error: HttpErrorResponse) => this.error.set(error.status === 404 ? 'missing' : 'failed'),
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  protected movement(figure: ChangeEffectFigure): string { return movementLabels[figure.movement]; }

  protected movementTone(figure: ChangeEffectFigure): 'success' | 'danger' | 'neutral' {
    return figure.movement === 'better' ? 'success' : figure.movement === 'worse' ? 'danger' : 'neutral';
  }

  protected overlapKind(kind: ChangeEffect['overlaps'][number]['kind']): string { return overlapLabels[kind]; }

  protected day(value: string): string { return value.slice(0, 10); }

  protected areaLabel(value: ChangeEffect): string {
    const members = value.area.teamMemberIds.length;
    const who = members === 1 ? '1 team member' : `${members} team members`;
    if (value.area.level === 'team') return `Team ${value.area.objectId} · ${who}`;
    if (value.area.level === 'instruction') return `Runs that used this ${this.kindLabel(value.area.objectKind).toLowerCase()} · ${who}`;
    return `${this.kindLabel(value.area.objectKind)} ${value.area.objectId} · ${who}`;
  }
}
