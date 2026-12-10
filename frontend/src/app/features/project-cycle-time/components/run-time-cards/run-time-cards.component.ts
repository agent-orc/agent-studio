import { ChangeDetectionStrategy, Component, computed, input, output, signal } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { TooltipDirective } from 'coding-agent-chat/shared';
import {
  RUN_TIME_CARD_RUN_KEYS,
  RUN_TIME_CARD_RUN_LABELS,
  RUN_TIME_CARD_WAIT_KEYS,
  RUN_TIME_CARD_WAIT_LABELS,
  type ProjectRunTimeCardsResponse,
  type RunTimeCardDay,
  type RunTimeCardRow,
  type RunTimeCardRunKey,
  type RunTimeCardWaitKey,
  type RunTimeStageBuilds,
} from '../../models/project-run-time.model';
import { dayLabel, formatHours, formatMinutes, formatShare } from '../cycle-time-run-time/run-time-format';

/** One stacked segment of a day row; `fill` is the swatch class suffix. */
interface DaySegment {
  key: string;
  label: string;
  fill: string;
  seconds: number;
  percent: number;
}

interface DayRow {
  day: string;
  label: string;
  cards: number;
  runSeconds: number;
  waitSeconds: number;
  widthPercent: number;
  segments: DaySegment[];
}

const STAGE_LABELS: Readonly<Record<string, string>> = {
  coding: 'Coding runs',
  review: 'Reviews',
  integration: 'Integration check',
};

/** Rows shown before "Show all cards". */
const CARD_PREVIEW = 25;

/**
 * Builds per completed card by stage, and each card's time split into build,
 * tests, model work and the waits of the cycle-time report (AGT-4740 follow-up):
 * a stacked bar per completion day with its table, the wait aggregates the
 * cycle-time report computes for the same window, and the per-card table.
 */
@Component({
  selector: 'app-run-time-cards',
  standalone: true,
  imports: [DisclosureMarkerComponent, TooltipDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './run-time-cards.component.html',
  styleUrl: './run-time-cards.component.scss',
})
export class RunTimeCardsComponent {
  readonly data = input.required<ProjectRunTimeCardsResponse>();
  readonly openTask = output<{ jobId: string; watchPath: string }>();

  readonly showAll = signal(false);
  readonly runKeys = RUN_TIME_CARD_RUN_KEYS;
  readonly waitKeys = RUN_TIME_CARD_WAIT_KEYS;

  readonly builds = computed<RunTimeStageBuilds[]>(() => this.data().builds);

  /** The cycle-time resource waits, then its human wait total: the same numbers as the cycle-time report. */
  readonly waits = computed(() => {
    const d = this.data();
    const human = d.flow.find(f => f.stage === 'humanWait');
    return [
      ...d.waits.map(w => ({ id: w.id, label: w.label, aggregate: w.duration, share: w.shareOfMachineCycle })),
      ...(human ? [{ id: 'humanWait', label: 'Human wait', aggregate: human, share: null as number | null }] : []),
    ];
  });

  readonly days = computed<DayRow[]>(() => {
    const rows = this.data().days.map(d => ({ d, segments: segments(d) }));
    const totals = rows.map(r => r.segments.reduce((sum, s) => sum + s.seconds, 0));
    const max = Math.max(0, ...totals);
    return rows.map(({ d, segments: parts }, index) => ({
      day: d.day,
      label: dayLabel(d.day),
      cards: d.cards,
      runSeconds: sum(d.runSeconds),
      waitSeconds: sum(d.waitSeconds),
      widthPercent: max > 0 ? (totals[index] / max) * 100 : 0,
      segments: parts.map(s => ({ ...s, percent: totals[index] > 0 ? (s.seconds / totals[index]) * 100 : 0 })),
    }));
  });

  /** Legend: every key that has time on some day, runs first. */
  readonly legend = computed(() => {
    const present = new Set(this.days().flatMap(d => d.segments.map(s => s.key)));
    return [...runParts(), ...waitParts()].filter(p => present.has(p.key));
  });

  readonly rows = computed<RunTimeCardRow[]>(() => {
    const rows = this.data().rows;
    return this.showAll() ? rows : rows.slice(0, CARD_PREVIEW);
  });
  readonly hiddenRows = computed(() => Math.max(0, this.data().rows.length - CARD_PREVIEW));

  readonly hours = formatHours;
  readonly minutes = formatMinutes;
  readonly share = formatShare;

  stage(stage: string): string {
    return STAGE_LABELS[stage] ?? stage;
  }

  runLabel(key: RunTimeCardRunKey): string {
    return RUN_TIME_CARD_RUN_LABELS[key];
  }

  waitLabel(key: RunTimeCardWaitKey): string {
    return RUN_TIME_CARD_WAIT_LABELS[key];
  }

  perCard(value: number | null): string {
    return value === null ? '–' : String(value);
  }

  run(row: { runSeconds: RunTimeCardDay['runSeconds'] }, key: RunTimeCardRunKey): string {
    const seconds = row.runSeconds[key] ?? 0;
    return seconds > 0 ? formatHours(seconds) : '–';
  }

  wait(row: { waitSeconds: RunTimeCardDay['waitSeconds'] }, key: RunTimeCardWaitKey): string {
    const seconds = row.waitSeconds[key] ?? 0;
    return seconds > 0 ? formatHours(seconds) : '–';
  }

  highLoad(row: RunTimeCardRow): string {
    return row.measuredCheckSeconds > 0 ? formatShare(row.highLoadCheckSeconds / row.measuredCheckSeconds) : '–';
  }

  completed(iso: string): string {
    return dayLabel(iso);
  }

  tooltip(day: DayRow): string {
    return [`${day.label}: ${day.cards} cards, run ${formatHours(day.runSeconds)}, waits ${formatHours(day.waitSeconds)}`,
      ...day.segments.map(s => `${s.label} ${formatHours(s.seconds)}`)].join(' · ');
  }

  open(row: RunTimeCardRow): void {
    this.openTask.emit({ jobId: row.taskId, watchPath: row.watchPath });
  }
}

function runParts(): { key: string; label: string; fill: string }[] {
  return RUN_TIME_CARD_RUN_KEYS.map(k => ({ key: `run:${k}`, label: RUN_TIME_CARD_RUN_LABELS[k], fill: k }));
}

function waitParts(): { key: string; label: string; fill: string }[] {
  return RUN_TIME_CARD_WAIT_KEYS.map(k => ({
    key: `wait:${k}`,
    label: RUN_TIME_CARD_WAIT_LABELS[k],
    fill: k === 'integration' ? 'integrationWait' : k,
  }));
}

function segments(day: RunTimeCardDay): Omit<DaySegment, 'percent'>[] {
  const run = runParts().map(p => ({ ...p, seconds: day.runSeconds[p.key.slice(4) as RunTimeCardRunKey] ?? 0 }));
  const wait = waitParts().map(p => ({ ...p, seconds: day.waitSeconds[p.key.slice(5) as RunTimeCardWaitKey] ?? 0 }));
  return [...run, ...wait].filter(s => s.seconds > 0);
}

function sum(values: Partial<Record<string, number>>): number {
  return Object.values(values).reduce((total: number, v) => total + (v ?? 0), 0);
}
