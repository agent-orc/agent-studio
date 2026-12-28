import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal } from '@angular/core';
import { DialogComponent } from '@studio/ui/components/dialog/dialog.component';
import { MenuComponent, type MenuItem } from '@studio/ui/components/menu/index';
import { AuthSessionState } from '../../../../services/auth.service';
import { MemberPlayerComponent } from '../../../round-player';
import { inRound, memberHref, type MemberPlace, type MemberRef } from '../../models/member-place';
import { MemberPlaceService } from '../../services/member-place.service';

/**
 * What a person can do with a member that a page names. The page renders it while the menu is
 * open; it closes with a choice, or together with the player that "Listen" opens.
 */
@Component({
  selector: 'app-member-menu',
  imports: [DialogComponent, MemberPlayerComponent, MenuComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './member-menu.html',
  styleUrl: './member-menu.scss',
})
export class MemberMenuComponent {
  private readonly places = inject(MemberPlaceService);
  protected readonly owner = inject(AuthSessionState).owner;

  readonly member = input.required<MemberRef>();
  readonly anchor = input.required<HTMLElement>();
  readonly closed = output<void>();

  protected readonly listening = signal(false);
  /** Read when the menu opens, so that most clicks find it. */
  protected readonly place = signal<MemberPlace | null | 'loading' | 'failed'>('loading');
  private reading: Promise<MemberPlace | null | 'failed'> = Promise.resolve(null);

  protected readonly items = computed<MenuItem[]>(() => [
    { kind: 'row', id: 'listen', label: 'Listen', ...(this.owner() ? {} : { disabled: true, hint: 'Owner only' }) },
    { kind: 'row', id: 'report', label: 'Report' },
    { kind: 'row', id: 'team', label: 'Team' },
    ...(this.owner() ? [{ kind: 'row', id: 'look', label: 'Look and voice' } as const] : []),
  ]);
  /** The member once it is found and has a place in a round. */
  protected readonly speaker = computed(() => {
    const place = this.place();
    return place && typeof place === 'object' && place.project && inRound(place) ? { ...place, project: place.project } : null;
  });

  constructor() {
    effect(onCleanup => {
      let current = true;
      onCleanup(() => { current = false; });
      this.place.set('loading');
      this.reading = this.places.find(this.member()).catch(() => 'failed' as const);
      void this.reading.then(place => { if (current) this.place.set(place); });
    });
  }

  /** The menu asks to close after every choice, so "Listen" has to be known by then. */
  protected choose(id: string): void {
    if (id === 'listen') this.listening.set(true);
    else void this.open(id as 'report' | 'team' | 'look');
  }

  protected close(): void {
    if (!this.listening()) this.closed.emit();
  }

  private async open(page: 'report' | 'team' | 'look'): Promise<void> {
    const [member, owner] = [this.member(), this.owner()];
    const place = await this.reading;
    window.location.hash = memberHref(page, member, place === 'failed' ? null : place, owner);
  }
}
