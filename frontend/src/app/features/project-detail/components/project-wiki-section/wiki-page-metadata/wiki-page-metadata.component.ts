import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import type { WikiCommitInfo, WikiPageStewardship } from '../../../../../models/project-docs.model';
import { wikiFormatTimestamp } from '../wiki-path.util';

@Component({
  selector: 'app-wiki-page-metadata',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './wiki-page-metadata.component.html',
  styleUrl: './wiki-page-metadata.component.scss',
})
export class WikiPageMetadataComponent {
  readonly path = input.required<string>();
  readonly folder = input.required<string>();
  readonly content = input.required<string>();
  readonly stewardship = input<WikiPageStewardship | null>();
  readonly lastCommit = input<WikiCommitInfo | null>();
  readonly revisionSha = input<string | null>();

  protected readonly pageRevision = computed(() => this.revisionSha()?.slice(0, 8) ?? this.lastCommit()?.shortSha);
  protected readonly formatTimestamp = wikiFormatTimestamp;

  protected readonly wordCount = computed(() => {
    const raw = this.content()
      .replace(/```[\s\S]*?```/g, ' ')
      .replace(/<[^>]+>/g, ' ')
      .replace(/[#>*_`[\]()!-]/g, ' ');
    return raw.trim() ? raw.trim().split(/\s+/).length : 0;
  });
}
