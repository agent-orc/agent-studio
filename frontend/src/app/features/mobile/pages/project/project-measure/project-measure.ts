import { ChangeDetectionStrategy, Component, computed, inject, input, linkedSignal, signal, viewChild } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { MobileSheetComponent } from '../../../../../components/mobile-sheet/mobile-sheet';
import { PublicDemoModeService } from '../../../../../services/public-demo-mode.service';
import {
  inputUnit, measurable, parseTarget, successNumber, valueText, type BriefNumber, type BriefProject,
} from '../../../models/project-brief';
import { OFFLINE_REASON } from '../../../models/state-line';
import { MobileConnectionService } from '../../../services/mobile-connection.service';
import { ProjectBriefService } from '../../../services/project-brief.service';
import { ProjectNumberComponent } from '../project-number/project-number';

const VERDICTS = { 'yes': 'Yes', 'no': 'Not at the moment', 'not-measured': 'Not measured yet' } as const;

/** "Is it successful?": the chosen number, or the choice for a person who may change the project settings. */
@Component({
  selector: 'app-project-measure',
  imports: [DisclosureMarkerComponent, MobileSheetComponent, PendingButtonDirective, ProjectNumberComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './project-measure.html',
  styleUrl: './project-measure.scss',
  host: { class: 'm-parts' },
})
export class ProjectMeasureComponent {
  readonly project = input.required<BriefProject>();

  private readonly projects = inject(ProjectBriefService);
  private readonly readOnly = inject(PublicDemoModeService).readOnly;
  private readonly sheet = viewChild(MobileSheetComponent);
  protected readonly offline = inject(MobileConnectionService).offline;
  protected readonly offlineReason = OFFLINE_REASON;

  protected readonly number = computed(() => successNumber(this.project()));
  protected readonly verdict = computed(() => VERDICTS[this.project().success?.verdict ?? 'not-measured']);
  protected readonly mayChoose = computed(() => this.project().canSetMeasure === true && !this.readOnly());
  protected readonly options = computed(() => measurable(this.project()));
  /** The person wants another number than the chosen one; another project or a new choice ends it. */
  protected readonly changing = linkedSignal({ source: () => `${this.project().id} ${this.project().success?.id} ${this.project().success?.target}`,
    computation: () => false });

  /** The number whose target the sheet asks for. */
  protected readonly option = signal<BriefNumber | null>(null);
  protected readonly sheetOpen = signal(false);
  protected readonly target = signal('');
  protected readonly busy = signal(false);
  protected readonly message = signal<string | null>(null);
  protected readonly question = computed(() => {
    const option = this.option();
    return option && { name: option.name, now: valueText(option.value, option.unit), unit: inputUnit(option.unit),
      direction: option.better === 'higher' ? 'at least' : 'at most' };
  });

  protected ask(option: BriefNumber): void {
    this.option.set(option);
    this.target.set('');
    this.message.set(null);
    this.sheetOpen.set(true);
  }

  protected typed(event: Event): void {
    this.target.set((event.target as HTMLInputElement).value);
    this.message.set(null);
  }

  protected async save(event: Event): Promise<void> {
    event.preventDefault();
    const option = this.option();
    if (!option || this.busy() || this.offline()) return;
    const target = parseTarget(this.target(), option.unit);
    if (target === null) {
      this.message.set(option.unit === 'percent' ? 'Please enter a number from 0 to 100.' : 'Please enter a number.');
      return;
    }
    this.busy.set(true);
    this.message.set(null);
    const failure = await this.projects.choose(this.project(), option.id, target);
    this.busy.set(false);
    if (failure) this.message.set(failure);
    else {
      this.changing.set(false);
      this.sheet()?.close();
    }
  }
}
