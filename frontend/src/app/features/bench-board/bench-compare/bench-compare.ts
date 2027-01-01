import { ChangeDetectionStrategy, Component, computed, input, linkedSignal, output } from '@angular/core';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import {
  BENCH_PHASE_IDS, benchLights, formatSignedTokens, formatTokens, latestScreenshotPhase, phaseScreenshot, screenshotUrl,
  shortRunId, tokenDifferences, type BenchPhaseId, type BenchRun,
} from '../models/bench-run';
import { BenchCheckLightsComponent } from '../bench-check-lights/bench-check-lights';

/**
 * Two runs side by side (AGT-5182): the 1400 px screenshot of the same phase,
 * both sets of check lights, and the token difference per phase and member
 * (right run minus left run). The phase starts at the latest phase both runs
 * have a screenshot for.
 */
@Component({
  selector: 'app-bench-compare',
  imports: [BenchCheckLightsComponent, SegmentedControlComponent],
  templateUrl: './bench-compare.html',
  styleUrl: './bench-compare.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BenchCompareComponent {
  readonly pair = input.required<readonly [BenchRun, BenchRun]>();
  readonly closed = output<void>();

  protected readonly phase = linkedSignal<BenchPhaseId>(() => {
    const [left, right] = this.pair();
    const shared = [...BENCH_PHASE_IDS].reverse()
      .find(id => phaseScreenshot(left, id, 1400) && phaseScreenshot(right, id, 1400));
    return shared ?? (latestScreenshotPhase(left) as BenchPhaseId | null) ?? 'P1';
  });
  protected readonly phaseOptions: readonly SegmentedOption<BenchPhaseId>[] = BENCH_PHASE_IDS
    .map(id => ({ value: id, label: id, testid: `bench-compare-phase-${id}` }));
  protected readonly sides = computed(() => this.pair().map(run => {
    const shot = phaseScreenshot(run, this.phase(), 1400);
    return {
      run,
      shortId: shortRunId(run.id),
      lights: benchLights(run),
      shot: shot ? { url: screenshotUrl(run, shot), alt: `${run.variant.id} ${this.phase()} at 1400 px` } : null,
    };
  }));
  protected readonly rows = computed(() => tokenDifferences(...this.pair()));
  protected readonly tokens = formatTokens;
  protected readonly signed = formatSignedTokens;
}
