import { ChangeDetectionStrategy, Component, inject, input } from '@angular/core';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { SERVERS_ROUTE } from '../../../models/mobile-route';
import { MobileRouteService } from '../../../services/mobile-route.service';

type ProjectsSegment = 'projects' | 'servers';

/** Switches the Projects page between the projects and the servers. */
@Component({
  selector: 'app-projects-segments',
  imports: [SegmentedControlComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './projects-segments.html',
})
export class ProjectsSegmentsComponent {
  readonly value = input.required<ProjectsSegment>();
  private readonly route = inject(MobileRouteService);
  protected readonly options: readonly SegmentedOption<ProjectsSegment>[] = [
    { value: 'projects', label: 'Projects', testid: 'projects-segment-projects' },
    { value: 'servers', label: 'Servers', testid: 'projects-segment-servers' },
  ];

  /** The other half of the same page takes its place, so Back leaves the page. */
  protected show(segment: ProjectsSegment): void {
    this.route.replace('projects', segment === 'servers' ? SERVERS_ROUTE.subPath : []);
  }
}
