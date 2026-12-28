import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { studioProjectSlug } from '../../../../core/navigation/studio-project-slug.util';
import { withRouteSegment } from '../../../../core/navigation/url-hash.util';
import { speakerRole, type SpeechMember, type SpeechState } from '../../models/round-speech';
import type { SpeechRead } from '../../services/round-speech.service';

interface Notice {
  readonly text: string;
  readonly link?: { readonly label: string; readonly route: (project: string) => string };
}

const NOTICES: Readonly<Record<SpeechState | 'loading' | 'failed', Notice>> = {
  loading: { text: 'Loading the spoken round' },
  failed: { text: 'The spoken round could not be read.' },
  ready: { text: '' },
  off: { text: 'The spoken round is switched off for this project.',
    link: { label: 'Open the setting', route: project => `/projects/${studioProjectSlug(project)}/settings` } },
  'no-key': { text: 'Studio has no key for the voice service yet.',
    link: { label: 'Open the workspace settings', route: () => '/workspace/settings' } },
  limit: { text: 'The limit for spoken text is reached. You can still read the round.' },
  preparing: { text: 'The sound is being prepared. Studio checks again every ten seconds.' },
  none: { text: 'There is nothing to play yet.' },
};

/** Why nothing can be played, in plain words, with the text to read instead. */
@Component({
  selector: 'app-round-notice',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-notice.html',
  styleUrl: './round-notice.scss',
})
export class RoundNoticeComponent {
  readonly read = input.required<SpeechRead>();
  readonly project = input.required<string>();
  /** The members whose text is shown. */
  readonly members = input.required<readonly SpeechMember[]>();
  readonly names = input.required<Readonly<Record<string, string>>>();
  readonly retry = output<void>();

  protected readonly state = computed(() => {
    const read = this.read();
    return typeof read === 'string' ? read : read.state === 'ready' ? 'none' : read.state;
  });
  protected readonly notice = computed(() => {
    const { text, link } = NOTICES[this.state()];
    return { text, link: link && { label: link.label, href: withRouteSegment(window.location.hash, link.route(this.project())) } };
  });
  protected readonly texts = computed(() => this.members().map(member => {
    const role = speakerRole(member.roleId).title;
    const name = this.names()[member.instanceId];
    return { id: member.instanceId, heading: name ? `${name}, ${role}` : role, parts: member.parts };
  }));
}
