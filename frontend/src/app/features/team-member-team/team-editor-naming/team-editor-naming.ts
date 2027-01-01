import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { NAMING_KINDS, NAMING_THEMES, namingLabel, namingStrategyOf, namingStrategyValue, type NamingKind, type NamingStrategy,
  type NamingStrategyValue, type NamingTheme } from '../team-editor.model';

/** AGT-4985: the team's naming strategy, preselected with the installation default. */
@Component({
  selector: 'app-team-editor-naming',
  templateUrl: './team-editor-naming.html',
  styleUrl: './team-editor-naming.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamEditorNamingComponent {
  readonly value = input<NamingStrategyValue | null | undefined>(null);
  readonly installation = input<NamingStrategy | null | undefined>(null);
  readonly disabled = input(false);
  readonly changed = output<NamingStrategyValue | null>();

  protected readonly kinds = NAMING_KINDS;
  protected readonly themes = NAMING_THEMES;
  protected readonly strategy = computed(() => namingStrategyOf(this.value()));
  protected readonly defaultLabel = computed(() => namingLabel(this.installation()));
  protected readonly names = computed(() => (this.strategy()?.names ?? []).join('\n'));

  protected choose(choice: string): void {
    if (choice === 'default') { this.changed.emit(null); return; }
    const current = this.strategy();
    this.changed.emit(namingStrategyValue({ ...current, kind: choice as NamingKind }));
  }

  protected chooseTheme(theme: string): void {
    this.changed.emit(namingStrategyValue({ kind: 'V4', theme: theme as NamingTheme }));
  }

  protected editList(text: string, order: string): void {
    const names = text.split('\n').map(name => name.trim()).filter(name => name.length > 0);
    this.changed.emit(namingStrategyValue({ kind: 'V5', names, order: order === 'random' ? 'random' : null }));
  }
}
