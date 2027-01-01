import { httpResource } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, input, output, signal } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { EmptyStateComponent } from '@studio/ui/components/empty-state/empty-state.component';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/loading-surface/loading-surface.component';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { DataGridComponent, GridCellDirective, type GridColumn } from '../../../../../components/data-grid';
import { IconComponent } from '../../../../../components/icon/icon.component';
import { duration } from '../full-checks';
import {
  IMPACTED_TESTS_SLIDER_STEPS, describeMatch, nearestSliderStep, selectedPaths,
  type ImpactedTestFileAudit, type ImpactedTestsCardAudit, type ImpactedTestsCardList,
  type ImpactedTestsCardSummary, type ImpactedTestsLimitOutcome, type ImpactedTestsRedTest,
} from './impacted-tests.model';

type HowChosen = 'limited' | 'all';
type TableRow = ImpactedTestFileAudit & { runs: boolean };
type RedTestRow = ImpactedTestsRedTest & { found: boolean };

const VISIBLE_ROW_CAP = 20;

/**
 * AGT-5785: the "Impacted tests" tab of the project's Builds & tests panel.
 * For a selected card's reviewed .NET change, shows the closest-first file
 * list its review ran against, why each file matched, and which waited for
 * the full check — replaying the review's own stored audit at 2/5/10/20
 * minute limits without ever calling back into a planner.
 */
@Component({
  selector: 'app-impacted-tests-tab',
  imports: [DataGridComponent, DisclosureMarkerComponent, EmptyStateComponent, GridCellDirective, IconComponent,
    LoadingSurfaceComponent, SegmentedControlComponent, SettingRowComponent, StatusIndicatorComponent],
  templateUrl: './impacted-tests-tab.html',
  styleUrl: './impacted-tests-tab.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ImpactedTestsTabComponent {
  readonly projectName = input.required<string>();
  readonly selectedCard = input<string | null>(null);
  readonly cardChange = output<string | null>();

  private readonly root = computed(() => '/api/projects/' + encodeURIComponent(this.projectName()) + '/impacted-tests');

  readonly cardSearch = signal('');
  readonly pickerOpen = signal(false);
  readonly cardList = httpResource<ImpactedTestsCardList>(() => ({
    url: this.root() + '/cards', params: { search: this.cardSearch().trim() },
  }));

  readonly audit = httpResource<ImpactedTestsCardAudit>(() => this.selectedCard()
    ? this.root() + '/cards/' + encodeURIComponent(this.selectedCard()!) : undefined);

  readonly mode = signal<HowChosen>('limited');
  readonly modeOptions: readonly SegmentedOption<HowChosen>[] = [
    { value: 'limited', label: 'Closest first, with a time limit' },
    { value: 'all', label: 'All that match' },
  ];

  private readonly pickedLimit = signal<number | null>(null);
  readonly sliderSteps = IMPACTED_TESTS_SLIDER_STEPS;
  readonly reviewLimit = computed(() => this.audit.value()?.audit?.timeLimitMinutes ?? IMPACTED_TESTS_SLIDER_STEPS[2]);
  readonly limitMinutes = computed(() => this.pickedLimit() ?? nearestSliderStep(this.reviewLimit()));
  readonly limitIndex = computed(() => Math.max(0, this.sliderSteps.indexOf(this.limitMinutes() as never)));
  readonly isReviewLimit = computed(() => this.limitMinutes() === nearestSliderStep(this.reviewLimit()));

  readonly showAll = signal(false);

  readonly explainerOpen = signal(false);

  private readonly legacy = computed(() => this.audit.value()?.mode === 'legacy');

  private readonly unlimitedOutcome = computed<ImpactedTestsLimitOutcome | null>(() => {
    const data = this.audit.value();
    if (!data?.audit) return null;
    // Zero on an audit written before this field existed: fall back to summing the (possibly
    // capped) file list rather than show a total of zero seconds, mirroring the endpoint's own
    // fallback for the same stored record.
    const totalSeconds = data.audit.totalSeconds
      || data.audit.files.reduce((sum, file) => sum + file.estimatedSeconds, 0);
    return {
      limitMinutes: 0, isReviewLimit: false, filesRun: data.audit.totalMatchedFiles,
      filesMatched: data.audit.totalMatchedFiles, filesWaiting: 0, runSeconds: totalSeconds, totalSeconds,
      earlierRedCaught: data.redTests.filter(test => test.matchedFilePath != null).length,
    };
  });

  private readonly limitedOutcome = computed<ImpactedTestsLimitOutcome | null>(() => {
    const data = this.audit.value();
    const minutes = this.limitMinutes();
    return data?.limits.find(limit => limit.limitMinutes === minutes) ?? null;
  });

  readonly outcome = computed(() => this.mode() === 'all' ? this.unlimitedOutcome() : this.limitedOutcome());

  private readonly runSet = computed(() => {
    const data = this.audit.value();
    if (!data?.audit || this.mode() === 'all') return null;
    return selectedPaths(data.audit.files, this.limitMinutes());
  });

  readonly rows = computed<TableRow[]>(() => {
    const data = this.audit.value();
    if (!data?.audit) return [];
    const runs = this.runSet();
    return data.audit.files.map(file => ({ ...file, runs: runs === null || runs.has(file.path) }));
  });

  readonly visibleRows = computed(() => this.showAll() ? this.rows() : this.rows().slice(0, VISIBLE_ROW_CAP));

  readonly redTestRows = computed<RedTestRow[]>(() => {
    const data = this.audit.value();
    const mode = this.mode();
    const minutes = this.limitMinutes();
    return (data?.redTests ?? []).map(test => ({
      ...test,
      found: test.matchedFilePath == null ? false
        : mode === 'all' ? true
          : test.limits.find(limit => limit.limitMinutes === minutes)?.found ?? false,
    }));
  });

  readonly selectedCardSummary = computed<ImpactedTestsCardSummary | null>(() => {
    const key = this.selectedCard();
    if (!key) return null;
    const detail = this.audit.value();
    return detail && detail.cardKey === key ? { cardKey: detail.cardKey, title: detail.title, reviewedAt: '' } : { cardKey: key, title: '', reviewedAt: '' };
  });

  readonly tableColumns: GridColumn[] = [
    { key: 'runs', header: 'Runs', role: 'state', width: '14%' },
    { key: 'path', header: 'Test file', role: 'identity', subKey: 'project', width: '32%' },
    { key: 'why', header: 'Why it matches', role: 'summary' },
    { key: 'time', header: 'Time', role: 'meta', numeric: true, width: '14%' },
  ];

  readonly rowId = (row: TableRow) => row.path;
  readonly isWaiting = (row: TableRow) => !row.runs;
  readonly formatSeconds = (seconds: number) => duration(seconds * 1000);
  readonly describeMatch = (row: ImpactedTestFileAudit) => describeMatch(row, this.legacy());

  constructor() {
    effect(() => {
      this.selectedCard();
      this.pickedLimit.set(null);
      this.mode.set('limited');
      this.showAll.set(false);
      this.explainerOpen.set(false);
    });
  }

  openPicker(): void { this.pickerOpen.set(true); }
  closePicker(): void { this.pickerOpen.set(false); }

  search(value: string): void {
    this.cardSearch.set(value);
    this.pickerOpen.set(true);
  }

  chooseCard(card: ImpactedTestsCardSummary): void {
    this.pickerOpen.set(false);
    this.cardSearch.set('');
    this.cardChange.emit(card.cardKey);
  }

  changeCard(): void {
    this.cardChange.emit(null);
    this.cardSearch.set('');
    this.pickerOpen.set(true);
  }

  pickLimit(step: number): void {
    this.pickedLimit.set(step);
  }

  onSlider(event: Event): void {
    const index = Number((event.target as HTMLInputElement).value);
    this.pickLimit(this.sliderSteps[Math.max(0, Math.min(this.sliderSteps.length - 1, index))]);
  }

  retry(): void {
    this.audit.reload();
    this.cardList.reload();
  }
}
