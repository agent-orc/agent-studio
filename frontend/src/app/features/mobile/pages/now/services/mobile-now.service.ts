import { Injectable, inject } from '@angular/core';
import { DeviceCopyStore } from '../../../services/device-copy.store';
import { LiveAnswer, type LiveSource } from '../../../services/live-answer';
import { onPersonGone } from '../../../services/person';
import type { NowResponse } from '../models/now.model';

/** Keeps `GET /api/operator/now` fresh while the Now page is open. */
@Injectable({ providedIn: 'root' })
export class MobileNowService extends LiveAnswer<NowResponse> {
  private readonly copy = inject(DeviceCopyStore);
  private readonly now: LiveSource<NowResponse> = {
    url: '/api/operator/now',
    refusals: [403],
    read: () => this.copy.read<NowResponse>('now'),
    write: (value, at) => this.copy.write('now', value, at),
    remove: () => this.copy.remove('now'),
  };

  constructor() {
    super();
    onPersonGone(() => this.forget());
  }

  protected source(): LiveSource<NowResponse> {
    return this.now;
  }
}
