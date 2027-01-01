import { ChangeDetectionStrategy, Component, computed, effect, inject, untracked } from '@angular/core';
import { GEMINI_SETTINGS_HREF } from '../../../models/gemini-key.model';
import { GeminiKeyService } from '../gemini-key.service';

/**
 * For every page with speech: one line that leads to the key card in Settings
 * while no key is stored. Only the Owner can store it, so nobody else sees it.
 */
@Component({
  selector: 'app-gemini-key-link',
  standalone: true,
  templateUrl: './gemini-key-link.component.html',
  styleUrl: './gemini-key-link.component.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class GeminiKeyLinkComponent {
  private readonly key = inject(GeminiKeyService);
  protected readonly href = GEMINI_SETTINGS_HREF;
  protected readonly shown = computed(() => this.key.isOwner() && this.key.state() === 'missing');

  constructor() {
    effect(() => {
      if (this.key.isOwner()) untracked(() => this.key.load());
    });
  }
}
