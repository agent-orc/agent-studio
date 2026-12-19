import { SourceCitationsComponent } from '../../../decision-records/source-citations/source-citations.component';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { toObservable, toSignal } from '@angular/core/rxjs-interop';
import { of } from 'rxjs';
import { catchError, distinctUntilChanged, map, startWith, switchMap } from 'rxjs/operators';
import { MarkdownViewComponent } from 'coding-agent-chat/markdown';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { ProjectDocsService } from '../../../../services/project-docs.service';
import type { CardWritingGuide } from '../../../../models/project-docs.model';

/** Load state of the guide; null while closed. */
interface GuideState {
  guide: CardWritingGuide | null;
  error: string | null;
}

/**
 * AGT-4726: the help panel of the create dialog with the project's effective
 * card-writing guide, the same text that authoring runs receive. The dialog
 * owns the toggle in its prompt toolbar; the guide loads when the panel opens
 * and again when the project changes while it is open.
 */
@Component({
  selector: 'app-card-writing-guide-help',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [SourceCitationsComponent, MarkdownViewComponent],
  templateUrl: './card-writing-guide-help.component.html',
  styleUrl: './card-writing-guide-help.component.scss',
})
export class CardWritingGuideHelpComponent {
  readonly projectName = input<string | null>(null);
  readonly open = input(false);

  private readonly docs = inject(ProjectDocsService);

  readonly state = toSignal(
    toObservable(computed(() => (this.open() ? this.projectName() : null))).pipe(
      distinctUntilChanged(),
      switchMap(project => project === null
        ? of<GuideState | null>(null)
        : this.docs.getCardWritingGuide(project).pipe(
          map((guide): GuideState | null => ({ guide, error: null })),
          catchError(() => of<GuideState | null>({ guide: null, error: 'The card-writing guide is unavailable for this project.' })),
          startWith<GuideState | null>({ guide: null, error: null }),
        )),
    ),
    { initialValue: null },
  );
}

/** What a host needs for the guide: the panel and the marker of its toggle. */
export const CARD_WRITING_GUIDE_IMPORTS = [CardWritingGuideHelpComponent, DisclosureMarkerComponent] as const;
