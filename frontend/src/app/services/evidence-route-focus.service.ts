import { DOCUMENT } from '@angular/common';
import { DestroyRef, Injectable, inject, signal } from '@angular/core';
import type { TaskInfo } from '../models/task.model';
import { routeSegmentOf } from '../core/navigation/url-hash.util';

/** Gives evidence links a target within an existing Studio route. */
@Injectable({ providedIn: 'root' })
export class EvidenceRouteFocusService {
  private readonly location = inject(DOCUMENT).location;
  private readonly hash = signal(this.location.hash);

  constructor() {
    const changed = () => this.hash.set(this.location.hash);
    window.addEventListener('hashchange', changed);
    window.addEventListener('popstate', changed);
    inject(DestroyRef).onDestroy(() => {
      window.removeEventListener('hashchange', changed);
      window.removeEventListener('popstate', changed);
    });
  }

  task(task: TaskInfo | null, kind: 'run' | 'step'): string | null {
    if (!task) return null;
    const [path, params] = this.route();
    const prefix = '/tasks/';
    if (!path.startsWith(prefix)) return null;
    // `/tasks/<key>` or `/tasks/<key>/<pane>` (AGT-5021).
    const reference = path.slice(prefix.length).split('/', 1)[0];
    const matches = [task.taskKey, task.key, task.displayKey, task.id]
      .some(key => key && encodeURIComponent(key).toUpperCase() === reference.toUpperCase());
    const focus = params.get('focus');
    return matches && focus?.startsWith(kind + ':') ? focus.slice(kind.length + 1) || null : null;
  }

  at(path: string, focus: string): boolean {
    const [current, params] = this.route();
    return current === path && params.get('focus') === focus;
  }

  private route(): [string, URLSearchParams] {
    this.hash();
    const [path = '', query = ''] = (routeSegmentOf(this.location.hash) ?? '').split('?', 2);
    return [path, new URLSearchParams(query)];
  }
}
