import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import type { WikiTree } from '../../../../../models/project-docs.model';

/** AGT-5441: says why the Wiki has no rows: the source cannot be read, or it holds no page yet. */
@Component({
  selector: 'app-wiki-no-pages',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './wiki-no-pages.component.html',
  styleUrl: './wiki-no-pages.component.scss',
})
export class WikiNoPagesComponent {
  readonly tree = input.required<WikiTree>();
}
