import { ChangeDetectionStrategy, Component, OnInit, inject, input, signal } from '@angular/core';
import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { CliModelSelectorComponent } from '../../../../components/cli-model-selector';
import type { CliType } from '../../../../models/task.model';
import { TaskService, type BriefCheckSettings } from '../../../../services/task.service';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';

/**
 * AGT-4727: the project setting of the brief check that runs when a card
 * enters Ready. One switch and the model of the check (default Codex
 * gpt-6.2-sol, thinking medium).
 */
@Component({
  selector: 'app-brief-check-settings-card',
  standalone: true,
  imports: [SettingGroupComponent, SettingRowComponent, CliModelSelectorComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './brief-check-settings-card.html',
  styleUrl: './brief-check-settings-card.scss',
})
export class BriefCheckSettingsCardComponent implements OnInit {
  readonly projectName = input.required<string>();
  private readonly tasks = inject(TaskService);

  readonly settings = signal<BriefCheckSettings | null>(null);
  readonly saving = signal(false);
  readonly error = signal<string | null>(null);

  ngOnInit(): void {
    this.tasks.getBriefCheckSettings(this.projectName()).subscribe({
      next: (settings) => this.settings.set(settings),
      error: () => this.error.set('The brief check setting could not be loaded.'),
    });
  }

  setEnabled(enabled: boolean): void {
    const current = this.settings();
    if (!current) return;
    this.save({ ...current.configured, enabled });
  }

  setModel(route: { cliType: CliType; model: string; thinkingLevel: string | null }): void {
    const current = this.settings();
    if (!current) return;
    this.save({ ...current.configured, cliType: route.cliType, model: route.model, thinkingLevel: route.thinkingLevel });
  }

  private save(setting: NonNullable<BriefCheckSettings['configured']>): void {
    this.saving.set(true);
    this.error.set(null);
    this.tasks.setBriefCheckSettings(this.projectName(), setting).subscribe({
      next: (settings) => {
        this.settings.set(settings);
        this.saving.set(false);
      },
      error: () => {
        this.saving.set(false);
        this.error.set('The brief check setting could not be saved.');
      },
    });
  }
}
