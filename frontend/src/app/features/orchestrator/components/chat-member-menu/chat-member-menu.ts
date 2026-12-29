import { ChangeDetectionStrategy, Component, effect, input, signal } from '@angular/core';
import { MemberMenuComponent, type MemberRef } from '../../../member-menu';
import { UNKNOWN_MEMBER } from '../../chat-opinion';

/** Picture and name of an author in the conversation library, in a message and in an opinion. */
const AUTHOR = ['conversation-message-author', 'opinion-author-name'].map(id => `[data-testid="${id}"]`).join();
const PICTURE = 'cac-participant-avatar';

/**
 * Opens the menu of a member from the conversation. The library has no event for its authors,
 * so this follows the clicks in the conversation and makes the names reachable by keyboard.
 */
@Component({
  selector: 'app-chat-member-menu',
  imports: [MemberMenuComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './chat-member-menu.html',
  styleUrl: './chat-member-menu.scss',
})
export class ChatMemberMenuComponent {
  readonly conversationHost = input.required<HTMLElement>();
  readonly project = input<string | null>(null);

  protected readonly opened = signal<{ readonly member: MemberRef; readonly anchor: HTMLElement } | null>(null);

  constructor() {
    effect(onCleanup => {
      const host = this.conversationHost();
      const click = (event: Event) => this.open(event);
      const key = (event: KeyboardEvent) => {
        if (event.key !== 'Enter' && event.key !== ' ') return;
        if (this.open(event)) event.preventDefault();
      };
      host.addEventListener('click', click);
      host.addEventListener('keydown', key);
      const mark = () => {
        for (const name of host.querySelectorAll<HTMLElement>(AUTHOR)) {
          if (name.hasAttribute('aria-haspopup') || !memberId(name)) continue;
          name.setAttribute('role', 'button');
          name.setAttribute('aria-haspopup', 'menu');
          name.tabIndex = 0;
        }
      };
      mark();
      const observer = typeof MutationObserver === 'undefined' ? null : new MutationObserver(mark);
      observer?.observe(host, { childList: true, subtree: true });
      onCleanup(() => {
        host.removeEventListener('click', click);
        host.removeEventListener('keydown', key);
        observer?.disconnect();
      });
    });
  }

  /** True when the event is on a member. */
  private open(event: Event): boolean {
    const target = event.target as Element;
    const part = target.closest?.(`${AUTHOR}, ${PICTURE}`);
    const id = part && memberId(part);
    if (!id) return false;
    // The name takes the focus back after the menu, also when the picture was clicked.
    const anchor = part.closest('[data-author-id]')!.querySelector<HTMLElement>(AUTHOR);
    if (!anchor) return false;
    anchor.focus({ preventScroll: true });
    this.opened.set({ member: { id, name: anchor.textContent!.trim(), project: this.project() }, anchor });
    return true;
  }
}

/** Null for the Owner, and for an opinion that names no member. */
function memberId(part: Element): string | null {
  const row = part.closest('[data-author-id]');
  const id = row?.getAttribute('data-author-id');
  return id && id !== 'owner' && row!.querySelector(AUTHOR)?.textContent?.trim() !== UNKNOWN_MEMBER ? id : null;
}
