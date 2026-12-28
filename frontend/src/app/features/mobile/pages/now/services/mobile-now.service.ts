import { Injectable, inject } from '@angular/core';
import { DeviceCopyStore } from '../../../services/device-copy.store';
import { LiveAnswer, type LiveSource } from '../../../services/live-answer';
import { onPersonGone } from '../../../services/person';
import type { NowResponse } from '../models/now.model';

/** Pages that only show the usage read it again after this time. */
const USAGE_FRESH_MS = 5 * 60_000;

/** Keeps `GET /api/operator/now` fresh while a page that shows it is open. */
@Injectable({ providedIn: 'root' })
export class MobileNowService extends LiveAnswer<NowResponse> {
  private readonly copy = inject(DeviceCopyStore);
  private readonly now: LiveSource<NowResponse> = {
    url: '/api/operator/now',
    refusals: [403],
    valid: response => Array.isArray(response?.unavailable),
    read: () => this.copy.read<NowResponse>('now'),
    write: (value, at) => this.copy.write('now', value, at),
    remove: () => this.copy.remove('now'),
  };

  constructor() {
    super();
    onPersonGone(() => this.forget());
  }

  /** For the usage in the page header: ask only when the last answer is older than five minutes. */
  ensure(): void {
    this.refreshWhenOlder(USAGE_FRESH_MS);
  }

  protected source(): LiveSource<NowResponse> {
    return this.now;
  }
}
