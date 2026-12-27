import type { IconText } from '../models/icon-name';

export type CopyState = 'idle' | 'copied' | 'failed';

const COPY: IconText = { icon: 'clipboard-list', text: 'Copy' };

/** Icon and words of a copy button: the idle label, then the result for a moment. */
export function copyFeedback(state: CopyState, idle: IconText = COPY, failedText = 'Copy failed'): IconText {
  switch (state) {
    case 'copied': return { icon: 'check-circle', text: 'Copied' };
    case 'failed': return { icon: 'alert-triangle', text: failedText };
    case 'idle':   return idle;
  }
}
