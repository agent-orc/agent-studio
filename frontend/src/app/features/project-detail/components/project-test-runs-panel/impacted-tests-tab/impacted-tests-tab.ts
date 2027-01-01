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
  IMPACTED_TESTS_SLIDER_STEPS, describeMatch,
  type ImpactedTestFileAudit, type ImpactedTestsCardAudit, type ImpactedTestsCardList,
  type ImpactedTestsCardSummary, type ImpactedTestsLimitOutcome, type ImpactedTestsRedTest,
} from './impacted-tests.model';

type HowChosen = 'limited' | 'all';
type TableRow = ImpactedTestFileAudit & { runs: boolean; wasRed: boolean };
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
  readonly cardList = httpResource<ImpactedTestsCardList>(() => this.selectedCard() ? undefined : ({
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
  readonly reviewLimit = computed(() => this.audit.value()?.audit?.timeLimitMinutes ?? IMPACTED_TESTS_SLIDER_STEPS[2]);
  readonly sliderSteps = computed(() =>
    [...new Set<number>([...IMPACTED_TESTS_SLIDER_STEPS, this.reviewLimit()])].sort((a, b) => a - b));
  readonly limitMinutes = computed(() => this.pickedLimit() ?? this.reviewLimit());
  readonly limitIndex = computed(() => Math.max(0, this.sliderSteps().indexOf(this.limitMinutes())));
  readonly isReviewLimit = computed(() => this.limitMinutes() === this.reviewLimit());

  readonly showAll = signal(false);

  readonly explainerOpen = signal(false);

  readonly legacy = computed(() => this.audit.value()?.mode === 'legacy');

  readonly replayed = computed(() => !this.legacy() && this.audit.value()?.audit?.files.some(file => file.selected == null));

  readonly omitted = computed(() => {
    const audit = this.audit.value()?.audit;
    return audit ? audit.totalMatchedFiles - audit.files.length : 0;
  });

  readonly outcome = computed<ImpactedTestsLimitOutcome | null>(() => {
    const data = this.audit.value();
    if (!data?.audit) return null;
    if (this.mode() === 'limited') {
      return data.limits.find(limit => limit.limitMinutes === this.limitMinutes()) ?? null;
    }
    const files = data.audit.files;
    const totalSeconds = files.reduce((sum, file) => sum + file.estimatedSeconds, 0);
    return {
      limitMinutes: 0, isReviewLimit: false, filesRun: files.length, filesMatched: files.length,
      filesWaiting: 0, runSeconds: totalSeconds, totalSeconds,
      earlierRedCaught: data.earlierRedMatched, selectedPaths: files.map(file => file.path),
    };
  });

  private readonly selectedPaths = computed(() => new Set(this.outcome()?.selectedPaths));

  readonly rows = computed<TableRow[]>(() => {
    const data = this.audit.value();
    if (!data?.audit) return [];
    const runs = this.selectedPaths();
    const red = new Set(data.redTests.map(test => test.matchedFilePath));
    return data.audit.files.map(file => ({ ...file, runs: runs.has(file.path), wasRed: red.has(file.path) }));
  });

  readonly visibleRows = computed(() => this.showAll() ? this.rows() : this.rows().slice(0, VISIBLE_ROW_CAP));

  readonly redTestRows = computed<RedTestRow[]>(() => {
    const data = this.audit.value();
    const runs = this.selectedPaths();
    return (data?.redTests ?? []).map(test => ({
      ...test,
      found: test.matchedFilePath !== null && runs.has(test.matchedFilePath),
    }));
  });

  readonly selectedCardSummary = computed(() => {
    const key = this.selectedCard();
    if (!key) return null;
    const detail = this.audit.hasValue() ? this.audit.value() : null;
    return { cardKey: key, title: detail?.cardKey === key ? detail.title : '' };
  });

  readonly tableColumns: GridColumn[] = [
    { key: 'runs', header: 'Runs', role: 'state', width: '18%' },
    { key: 'path', header: 'Test file', role: 'identity', subKey: 'project', width: '30%' },
    { key: 'why', header: 'Why it matches', role: 'summary' },
    { key: 'time', header: 'Estimate', role: 'meta', numeric: true, width: '15%' },
  ];

  readonly rowId = (row: TableRow) => row.path;
  readonly isWaiting = (row: TableRow) => !row.runs;
  readonly formatSeconds = (seconds: number) => duration(Math.round(seconds * 1000));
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

  navigatePicker(event: KeyboardEvent, picker: HTMLElement): void {
    if (event.key === 'Escape') {
      picker.querySelector('input')?.focus();
      this.pickerOpen.set(false);
      return;
    }
    if (!this.pickerOpen()) {
      if (event.key === 'ArrowDown') this.openPicker();
      return;
    }
    const options = Array.from(picker.querySelectorAll<HTMLElement>('[role="option"]'));
    const index = options.indexOf(event.target as HTMLElement);
    if (index < 0 && event.key !== 'ArrowDown') return;
    switch (event.key) {
      case 'ArrowDown': options[Math.min(index + 1, options.length - 1)]?.focus(); break;
      case 'ArrowUp': (options[index - 1] ?? picker.querySelector('input'))?.focus(); break;
      case 'Home': options[0]?.focus(); break;
      case 'End': options.at(-1)?.focus(); break;
      default: return;
    }
    event.preventDefault();
    event.stopPropagation();
  }

  leavePicker(event: FocusEvent): void {
    const picker = event.currentTarget as HTMLElement;
    if (!picker.contains(event.relatedTarget as Node | null)) this.pickerOpen.set(false);
  }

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
    this.pickLimit(this.sliderSteps()[Math.max(0, Math.min(this.sliderSteps().length - 1, index))]);
  }

  retry(): void {
    this.audit.reload();
  }
}
