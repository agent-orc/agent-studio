import { ChangeDetectionStrategy, Component, computed } from '@angular/core';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { MobileMarkComponent } from '../../../kit/mobile-mark/mobile-mark';
import { MobilePageComponent } from '../../../kit/mobile-page/mobile-page';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import { serverLoads, serversLead } from '../../../models/server-brief';
import { ProjectsSegmentsComponent } from '../projects-segments/projects-segments';
import { serversPage } from '../servers-page';

/** Every server with its load and the one thing to know about it, `#/m/projects/servers`. The server puts those that need a look first. */
@Component({
  selector: 'app-servers-list',
  imports: [MobileLinkDirective, MobileMarkComponent, MobilePageComponent, MobileStateComponent, ProjectsSegmentsComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './servers-list.html',
  styleUrl: './servers-list.scss',
})
export class ServersListComponent {
  protected readonly page = serversPage();
  protected readonly lead = computed(() => serversLead(this.page.brief()?.servers ?? []));
  protected readonly rows = computed(() => this.page.brief()?.servers.map(server => ({ server, loads: serverLoads(server) })) ?? null);
}
