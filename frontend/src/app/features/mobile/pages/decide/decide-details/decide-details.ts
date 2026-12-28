import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';
import { MobileSheetComponent } from '../../../../../components/mobile-sheet/mobile-sheet';
import { cardKeyOf, proofText, type DecideQuestion } from '../../../../decide';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { readableFacts } from '../models/decide-text';

/** The rows below the answer: everything else Studio knows of the question with its files, and its card or the document it stands in. */
@Component({
  selector: 'app-mobile-decide-details',
  imports: [MobileLinkDirective, MobileSheetComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decide-details.html',
  styleUrl: './decide-details.scss',
})
export class DecideDetailsComponent {
  readonly question = input.required<DecideQuestion>();

  protected readonly open = signal(false);
  protected readonly proofText = proofText;
  protected readonly facts = computed(() => readableFacts(this.question()));
  protected readonly label = computed(() => this.question().kind === 'approval' ? 'Show the request'
    : this.question().fileCount > 0 ? 'Details and proof' : 'Details');
  protected readonly cardKey = computed(() => cardKeyOf(this.question().item));
  protected readonly document = computed(() => {
    const { item, detail } = this.question();
    return item.subjectKind === 'dossier' && item.project && detail ? { title: detail.title, path: [item.project, item.subjectKey] } : null;
  });
}
