import { HttpClient } from '@angular/common/http';
import { computed, effect, inject, Injectable } from '@angular/core';
import { EMPTY, Subject, catchError, concatMap, fromEvent, merge, timer } from 'rxjs';
import { NotificationService } from '@studio/ui/services/notification.service';
import { AuthService } from '../../services/auth.service';
import { magazineHref } from '../studio-shell/services/studio-route';

interface OwnerNotice {
  eventId: string;
  scope: string;
  slug: string;
  revision: number;
  title: string;
}

const SYNC_INTERVAL_MS = 15_000;

@Injectable({ providedIn: 'root' })
export class MagazineOwnerNotificationService {
  private readonly auth = inject(AuthService);
  private readonly http = inject(HttpClient);
  private readonly notifications = inject(NotificationService);

  private readonly recipient = computed(() => {
    const status = this.auth.status();
    return status?.profile === 'networked' && !status.standaloneTaskServer
      && status.authenticated && status.user?.role === 'owner' && this.auth.studioAllowed()
      ? status.user.id : null;
  });

  constructor() {
    effect((onCleanup) => {
      if (typeof window === 'undefined' || !this.recipient()) return;

      const clientId = window.crypto.randomUUID();
      const visible = new Map<string, number>();
      const dismissed = new Set<string>();
      const syncNow = new Subject<void>();
      const subscription = merge(timer(0, SYNC_INTERVAL_MS), fromEvent(window, 'online'), syncNow).pipe(
        concatMap(() => this.http.post<{ notices: OwnerNotice[] }>('/api/magazine/owner-notifications', {
          clientId,
          displayed: [...visible.keys()],
          dismissed: [...dismissed],
        }, { timeout: 10_000 }).pipe(
          // The next poll or online event retries with the same claim and acknowledgements.
          catchError(() => EMPTY),
        )),
      ).subscribe(({ notices }) => {
        const open = new Set(notices.map(notice => notice.eventId));
        for (const [id, toast] of visible) {
          if (open.has(id)) continue;
          this.notifications.dismiss(toast);
          visible.delete(id);
          dismissed.delete(id);
        }
        let displayed = false;
        for (const notice of notices) {
          if (visible.has(notice.eventId)) continue;
          const toast = this.notifications.notify({
            kind: 'warning',
            title: 'Magazine request',
            message: notice.title,
            actions: [
              {
                label: 'Open article',
                testId: 'magazine-notification-open',
                primary: true,
                callback: () => { window.location.hash = magazineHref(notice, window.location.hash); },
              },
              { label: 'Dismiss', testId: 'magazine-notification-dismiss' },
            ],
            onDismissRequest: () => {
              if (dismissed.has(notice.eventId)) return;
              dismissed.add(notice.eventId);
              syncNow.next();
            },
          });
          visible.set(notice.eventId, toast);
          displayed = true;
        }
        if (displayed) queueMicrotask(() => syncNow.next());
      });
      onCleanup(() => {
        subscription.unsubscribe();
        syncNow.complete();
        visible.forEach(toast => this.notifications.dismiss(toast));
      });
    });
  }
}
