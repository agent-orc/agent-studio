import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { NowTickService } from '../../../../../../services/now-tick.service';
import { clock, momentText } from '../../../models/round-text';
import { reasonText } from '../../../models/round-page';
import { durationText, isOpen, reportsText, startedByText, tokenText } from '../../models/round-run';
import { loaded } from '../../models/setup-part';
import { RoundSetupService } from '../../services/round-setup.service';
import { SetupPartNoteComponent } from '../setup-part-note/setup-part-note';

/** Every run with its cost, newest first. */
@Component({
  selector: 'app-earlier-runs',
  imports: [SetupPartNoteComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './earlier-runs.html',
  styleUrl: './earlier-runs.scss',
})
export class EarlierRunsComponent {
  private readonly now = inject(NowTickService).now;
  protected readonly setup = inject(RoundSetupService);

  protected readonly rows = computed(() => {
    const now = new Date(this.now());
    return loaded(this.setup.runs())?.map(run => {
      const at = new Date(run.startedAtUtc);
      const moment = momentText(at, now);
      return {
        id: run.id, start: moment.includes(':') ? moment : `${moment}, ${clock(at)}`, startedBy: startedByText(run), reports: reportsText(run),
        tokens: tokenText(run.tokens), time: isOpen(run) ? 'Still writing' : durationText(run.startedAtUtc, run.finishedAtUtc),
        reasons: run.members.filter(member => member.state === 'failed').map(member => `${this.setup.label(member.roleId)}: ${reasonText(member.reason)}`),
      };
    });
  });
}
