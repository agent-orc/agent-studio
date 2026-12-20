import { ChangeDetectionStrategy, Component, computed, input, output, signal } from '@angular/core';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import {
  BENCH_PHASE_IDS, benchLights, benchTotals, formatCost, formatDuration, formatTokens, latestScreenshotPhase, phaseScreenshot,
  phaseSummary, runStateLabel, runStateTone, screenshotUrl, shortRunId, type BenchRun,
} from '../models/bench-run';
import { BenchCheckLightsComponent } from '../bench-check-lights/bench-check-lights';

type TileView = 'latest' | typeof BENCH_PHASE_IDS[number];

interface TileShot { readonly width: number; readonly url: string; readonly alt: string; }

/**
 * One benchmark run on the board (AGT-5182): the 1400 px screenshot of the
 * last phase with screenshots, phase chips P1 to P5 that show one phase's
 * screenshots at both widths, the six check lights, and tokens, cost, time
 * and interventions summed from run.json.
 */
@Component({
  selector: 'app-bench-run-tile',
  imports: [BenchCheckLightsComponent, SegmentedControlComponent, StatusIndicatorComponent],
  templateUrl: './bench-run-tile.html',
  styleUrl: './bench-run-tile.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BenchRunTileComponent {
  readonly run = input.required<BenchRun>();
  /** True while the run is one of the two compared runs. */
  readonly compared = input(false);
  readonly compareToggle = output<string>();

  protected readonly view = signal<TileView>('latest');
  protected readonly totals = computed(() => benchTotals(this.run()));
  protected readonly lights = computed(() => benchLights(this.run()));
  protected readonly latestPhase = computed(() => latestScreenshotPhase(this.run()));
  protected readonly phaseOptions = computed<readonly SegmentedOption<TileView>[]>(() => [
    { value: 'latest', label: 'Latest', testid: 'bench-phase-latest', tooltip: 'Latest 1400 px screenshot' },
    ...BENCH_PHASE_IDS.map(id => ({
      value: id as TileView,
      label: id,
      testid: `bench-phase-${id}`,
      tooltip: phaseSummary(this.run(), id),
      disabled: !phaseScreenshot(this.run(), id, 1400) && !phaseScreenshot(this.run(), id, 390),
    })),
  ]);
  protected readonly shots = computed<readonly TileShot[]>(() => {
    const run = this.run();
    const view = this.view();
    const phaseId = view === 'latest' ? this.latestPhase() : view;
    if (!phaseId) return [];
    const widths = view === 'latest' ? [1400] : [1400, 390];
    return widths.flatMap(width => {
      const shot = phaseScreenshot(run, phaseId, width);
      return shot ? [{ width, url: screenshotUrl(run, shot), alt: `${run.variant.id} ${phaseId} at ${width} px` }] : [];
    });
  });
  protected readonly shownPhase = computed(() => this.view() === 'latest' ? this.latestPhase() : this.view());
  protected readonly stateTone = computed(() => runStateTone(this.run().state));
  protected readonly stateLabel = computed(() => runStateLabel(this.run().state));
  protected readonly shortId = computed(() => shortRunId(this.run().id));
  protected readonly tokens = formatTokens;
  protected readonly cost = formatCost;
  protected readonly duration = formatDuration;
}
