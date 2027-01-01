import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, effect, inject, input, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { GEMINI_SETTINGS_HREF } from '../../../../models/gemini-key.model';
import { voiceConversationUrl, type VoiceConversationState } from '../../../../models/voice-conversation.model';

/** AGT-5520: only the Owner switches the voice conversation of the morning round on, and it is off by default. */
@Component({
  selector: 'app-voice-conversation-settings',
  imports: [SettingGroupComponent, SettingRowComponent, PendingButtonDirective],
  templateUrl: './voice-conversation-settings.html',
  styleUrl: './voice-conversation-settings.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class VoiceConversationSettingsComponent {
  private readonly http = inject(HttpClient);
  private readonly destroy = inject(DestroyRef);
  readonly projectName = input.required<string>();
  readonly setting = signal<VoiceConversationState | null>(null);
  readonly draft = signal(false);
  readonly saving = signal(false);
  readonly message = signal('');
  readonly error = signal('');
  protected readonly keyHref = GEMINI_SETTINGS_HREF;

  constructor() {
    effect(onCleanup => {
      const project = this.projectName();
      this.setting.set(null);
      this.saving.set(false);
      this.message.set('');
      this.error.set('');
      const read = this.http.get<VoiceConversationState>(voiceConversationUrl(project)).subscribe({
        next: value => this.apply(value),
        error: () => this.error.set('The voice setting could not be loaded.'),
      });
      onCleanup(() => read.unsubscribe());
    });
  }

  change(enabled: boolean): void {
    this.draft.set(enabled);
    this.message.set('');
    this.error.set('');
  }

  save(): void {
    const current = this.setting();
    if (!current?.canEdit || this.saving()) return;
    this.saving.set(true);
    this.change(this.draft());
    this.http.put<VoiceConversationState>(voiceConversationUrl(this.projectName()), { enabled: this.draft() })
      .pipe(takeUntilDestroyed(this.destroy)).subscribe({
        next: value => {
          // The answer for the project shown before.
          if (this.setting() !== current) return;
          this.apply(value);
          this.saving.set(false);
          this.message.set('Voice setting saved.');
        },
        error: () => {
          if (this.setting() !== current) return;
          this.saving.set(false);
          this.error.set('The voice setting could not be saved.');
        },
      });
  }

  private apply(value: VoiceConversationState): void {
    this.setting.set(value);
    this.draft.set(value.enabled);
  }
}
