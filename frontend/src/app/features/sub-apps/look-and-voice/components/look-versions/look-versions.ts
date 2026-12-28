import { ChangeDetectionStrategy, Component, computed, inject, output, resource, signal } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { DialogComponent } from '@studio/ui/components/dialog/dialog.component';
import { PICTURE_SETS } from '../../../../../domain/team/team-presentation';
import type { LookVersion } from '../../models/look-team';
import { LookService } from '../../services/look.service';

/** The last ten changes of look and voice. Choosing one puts it into the draft and saves nothing. */
@Component({
  selector: 'app-look-versions',
  imports: [DialogComponent, LoadingSurfaceComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './look-versions.html',
  styleUrl: './look-versions.scss',
})
export class LookVersionsComponent {
  protected readonly look = inject(LookService);

  readonly closeRequest = output<void>();

  protected readonly versions = resource({ loader: () => this.look.versions() });
  protected readonly rows = computed(() => this.versions.hasValue() ? this.versions.value().map(version => ({
    version,
    at: new Date(version.atUtc).toLocaleString('en-GB', { day: 'numeric', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit' }),
    set: PICTURE_SETS.find(set => set.id === version.style?.set)?.label ?? 'No picture set',
    pictures: this.look.members().flatMap(member => version.members[member.id]?.portrait ?? []).slice(0, 6),
  })) : []);
  /** Pictures that did not load leave their place empty. */
  protected readonly missing = signal<ReadonlySet<string>>(new Set());

  protected async use(version: LookVersion): Promise<void> {
    if (await this.look.useVersion(version)) this.closeRequest.emit();
  }

  protected drop(picture: string): void {
    this.missing.update(missing => new Set(missing).add(picture));
  }
}
