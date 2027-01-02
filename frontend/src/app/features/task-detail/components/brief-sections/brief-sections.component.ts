import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { MarkdownViewComponent } from 'coding-agent-chat/markdown';
import type { TaskInfo } from '../../../../models/task.model';
import { formatDayTime } from '../../../../services/format.util';
import type { TaskRefinementEntry } from '../../../run-timeline';
import { resolveProtocolImageSrc } from '../protocol-pane/protocol-image-resolver';
import { briefSections } from './brief-text';

/** AGT-5865: the full brief, one panel for each section, and the later orders with the newest first. */
@Component({
  selector: 'app-brief-sections',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MarkdownViewComponent],
  templateUrl: './brief-sections.component.html',
  styleUrl: './brief-sections.component.scss',
})
export class BriefSectionsComponent {
  readonly task = input.required<TaskInfo>();
  readonly markdown = input.required<string>();
  readonly orders = input<readonly TaskRefinementEntry[]>([]);

  protected readonly sections = computed(() => briefSections(this.markdown()));
  protected readonly newestFirst = computed(() => [...this.orders()].reverse()
    .map(order => ({ ...order, author: order.actor === 'operator' ? 'Operator' : 'Agent', time: formatDayTime(order.at) })));
  protected readonly imageResolver = computed<(src: string) => string>(() => {
    const { id, watchPath } = this.task();
    return src => resolveProtocolImageSrc(src, id, watchPath);
  });
}
