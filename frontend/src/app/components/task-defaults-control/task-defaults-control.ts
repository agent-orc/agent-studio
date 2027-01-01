import { ChangeDetectionStrategy, Component, OnInit, ViewEncapsulation, computed, inject, input, output, signal } from '@angular/core';
import type { CliType } from '../../models/task.model';
import { CLI_TYPES } from '../../models/task.model';
import { NotificationService } from '@studio/ui/services/notification.service';
import { AuthSessionState } from '../../services/auth.service';
import { ClientDefaultsService } from '../../services/client-defaults.service';
import { CliModelSelectorComponent } from '../cli-model-selector';

const CLI_KEY = 'defaultCliType';
const MODEL_KEY = 'defaultModel:';
const THINKING_KEY = 'defaultThinkingLevel:';

/** Current defaults for creating a task, edited in Workspace settings. */
@Component({
  selector: 'app-task-defaults-control', standalone: true, imports: [CliModelSelectorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  encapsulation: ViewEncapsulation.None,
  templateUrl: './task-defaults-control.html',
  styleUrl: './task-defaults-control.scss',
})
export class TaskDefaultsControlComponent implements OnInit {
  private readonly defaults = inject(ClientDefaultsService);
  private readonly auth = inject(AuthSessionState);
  private readonly notifications = inject(NotificationService);
  readonly saving = signal(false);
  readonly locked = computed(() => {
    const status = this.auth.status();
    return status?.profile === 'public-demo-readonly' ||
      (status?.profile === 'networked' && ['viewer', 'contributor'].includes(status.user?.role ?? 'viewer'));
  });
  readonly triggerTestid = input('workspace-default-agent');
  readonly cli = signal<CliType>(this.readCli());
  readonly model = signal(this.readModel(this.cli()));
  readonly thinking = signal(this.readThinking(this.cli()));
  /** "No model" is a fact only once the server has answered; null keeps the selector's own label (AGT-5403). */
  readonly emptyModelLabel = signal<string | null>('Loading model');
  readonly cliChange = output<CliType>();
  readonly modelChange = output<{ cliType: CliType; model: string; thinkingLevel: string | null }>();

  ngOnInit(): void {
    this.saving.set(true);
    this.defaults.getDefaults().subscribe({
      next: saved => {
        if (saved.defaultCliType && (CLI_TYPES as string[]).includes(saved.defaultCliType)) {
          this.cli.set(saved.defaultCliType as CliType);
          this.model.set(saved.defaultModel ?? '');
          this.thinking.set(saved.defaultThinkingLevel);
        }
        this.emptyModelLabel.set(null);
        this.saving.set(false);
      },
      error: () => {
        this.emptyModelLabel.set('Model not available');
        this.saving.set(false);
      },
    });
  }

  commit(change: { cliType: CliType; model: string; thinkingLevel: string | null }): void {
    if (this.locked() || this.saving()) return;
    if (change.cliType === this.cli() && change.model === this.model() && change.thinkingLevel === this.thinking()) return;
    this.saving.set(true);
    this.defaults.setDefaults(change.cliType, change.model, change.thinkingLevel).subscribe({
      next: saved => {
        const previous = this.cli();
        const cli = (saved.defaultCliType ?? change.cliType) as CliType;
        const model = saved.defaultModel ?? '';
        const thinkingLevel = saved.defaultThinkingLevel;
        this.cli.set(cli);
        this.model.set(model);
        this.thinking.set(thinkingLevel);
        this.emptyModelLabel.set(null);
        localStorage.setItem(CLI_KEY, cli);
        if (model) localStorage.setItem(MODEL_KEY + cli, model);
        else localStorage.removeItem(MODEL_KEY + cli);
        if (thinkingLevel) localStorage.setItem(THINKING_KEY + cli, thinkingLevel);
        else localStorage.removeItem(THINKING_KEY + cli);
        if (previous !== cli) this.cliChange.emit(cli);
        this.modelChange.emit({ cliType: cli, model, thinkingLevel });
        this.saving.set(false);
        this.notifications.success('Default coding agent saved.');
      },
      error: () => {
        this.saving.set(false);
        this.notifications.error('Default coding agent could not be saved.');
      },
    });
  }

  private readCli(): CliType {
    const stored = localStorage.getItem(CLI_KEY) as CliType | null;
    return stored && (CLI_TYPES as string[]).includes(stored) ? stored : 'claude';
  }
  private readModel(cli: CliType): string { return localStorage.getItem(MODEL_KEY + cli) ?? ''; }
  private readThinking(cli: CliType): string | null { return localStorage.getItem(THINKING_KEY + cli); }
}
