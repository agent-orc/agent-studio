import { KeyValuePipe, NgTemplateOutlet } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, TemplateRef, effect, inject, input, output, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { ChangePreviewComponent } from '../../change-impact/change-preview/change-preview.component';
import { changePreviewHeaders, type ChangePreviewRequest } from '../../change-impact/change-impact.model';
import type { TeamMemberAttributes, TeamMemberEntry } from '../team-member-team-view/team-member-team.model';

/**
 * A team member's settings: attributes and model category. AGT-4977: saving shows the
 * consequences first (who uses the member, open cards, running decisions and the weekly
 * cost before and after), and the save sends the preview it showed.
 */
@Component({
  selector: 'app-team-member-settings',
  imports: [KeyValuePipe, NgTemplateOutlet, ChangePreviewComponent],
  templateUrl: './team-member-settings.html',
  styleUrl: './team-member-settings.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamMemberSettingsComponent {
  private readonly http = inject(HttpClient);
  readonly person = input.required<TeamMemberEntry>();
  readonly workspaceId = input.required<string>();
  readonly modelCategories = input<readonly string[]>([]);
  readonly disabled = input(false);
  readonly verification = input<TemplateRef<unknown>>();
  readonly saved = output<void>();
  readonly failed = output<{ failure: unknown; member: string }>();
  protected readonly attributes = signal<TeamMemberAttributes | null>(null);
  /** The model category the Owner sets; empty keeps the Agent role's. */
  protected readonly modelCategory = signal('');
  protected readonly preview = signal<ChangePreviewRequest | null>(null);
  protected readonly saving = signal(false);

  constructor() {
    effect(() => {
      const active = this.person().activation;
      this.attributes.set(active ? structuredClone(active.attributes) : null);
      this.modelCategory.set(active?.settings?.attributes?.modelCategory ?? '');
      this.preview.set(null);
    });
  }

  protected roleLabel(role: string): string { return role.replace(/[-_]/g, ' ').replace(/\b\w/g, letter => letter.toUpperCase()); }

  /** The Agent role's model category, shown as the default choice. */
  protected roleModelCategory(): string {
    const person = this.person();
    return (person.activation?.descriptor ?? person.descriptor).model?.capabilityClass ?? 'Balanced';
  }

  protected edit<K extends keyof TeamMemberAttributes>(key: K, value: TeamMemberAttributes[K]): void {
    const current = this.attributes(); if (current) this.attributes.set({ ...current, [key]: value });
    this.preview.set(null);
  }
  protected editFocus(key: string, value: number): void {
    const current = this.attributes(); if (!current?.focus) return;
    this.attributes.set({ ...current, focus: { ...current.focus, [key]: value } });
    this.preview.set(null);
  }
  protected editModelCategory(value: string): void { this.modelCategory.set(value); this.preview.set(null); }
  protected focusTotal(): number { return Object.values(this.attributes()?.focus ?? {}).reduce((sum, value) => sum + value, 0); }
  protected canSave(): boolean {
    const attributes = this.attributes();
    return !!attributes && !this.saving() && !this.disabled() && (attributes.focus == null || this.focusTotal() === 100) &&
      attributes.thoroughness >= 1 && attributes.thoroughness <= 5 &&
      attributes.signalThreshold >= 0 && attributes.signalThreshold <= 100;
  }

  protected review(): void {
    if (!this.canSave()) return;
    const person = this.person();
    const category = this.modelCategory();
    this.preview.set({
      kind: 'team-member', id: person.activation?.instanceId ?? person.id, workspaceId: this.workspaceId(),
      change: { action: 'settings', ...(category ? { modelCategory: category } : { resetModelCategory: this.resetsCategory() }) },
    });
  }

  protected async save(previewId: string): Promise<void> {
    const attributes = this.attributes(); if (!attributes || !this.canSave()) return;
    const category = this.modelCategory();
    this.saving.set(true);
    try {
      await firstValueFrom(this.http.put(
        `/api/workspaces/${encodeURIComponent(this.workspaceId())}/team-members/${encodeURIComponent(this.person().id)}/attributes`,
        { attributes: category ? { ...attributes, modelCategory: category } : attributes, ...(this.resetsCategory() ? { resetModelCategory: true } : {}) },
        { headers: changePreviewHeaders(previewId) }));
      this.preview.set(null);
      this.saved.emit();
    } catch (failure) { this.failed.emit({ failure, member: this.person().title }); }
    finally { this.saving.set(false); }
  }

  private resetsCategory(): boolean {
    return !this.modelCategory() && !!this.person().activation?.settings?.attributes?.modelCategory;
  }
}
