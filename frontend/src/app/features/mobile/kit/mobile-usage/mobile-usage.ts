import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { forecastText, usageLabel, usageRows } from '../../models/usage';
import { age } from '../../pages/now/models/now-text';
import { MobileNowService } from '../../pages/now/services/mobile-now.service';
import { MobileConnectionService } from '../../services/mobile-connection.service';
import { MobileSheetComponent } from '../../../../components/mobile-sheet/mobile-sheet';

/** One small ring per AI provider in the header of every main page; a tap shows the week of each provider. */
@Component({
  selector: 'app-mobile-usage',
  imports: [MobileSheetComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './mobile-usage.html',
  styleUrl: './mobile-usage.scss',
})
export class MobileUsageComponent {
  private readonly now = inject(MobileNowService);
  protected readonly open = signal(false);
  protected readonly response = this.now.response;
  protected readonly rows = computed(() => usageRows(this.response(), this.now.clock())
    .map(row => ({ ...row, width: Math.min(row.used, 100), forecast: forecastText(row) })));
  protected readonly label = computed(() => this.response() ? usageLabel(this.rows()) : 'Tokens this week: not loaded yet. Show details');
  /** How old the numbers are when they are not from the last refresh. */
  protected readonly oldAge = computed(() => this.now.fromCopy() || this.now.failed() ? age(this.now.ageMs()) : null);
  protected readonly failed = this.now.failed;

  constructor() {
    this.now.ensure();
    inject(MobileConnectionService).onReturn(() => this.now.ensure());
    const onVisible = () => { if (document.visibilityState === 'visible') this.now.ensure(); };
    document.addEventListener('visibilitychange', onVisible);
    inject(DestroyRef).onDestroy(() => document.removeEventListener('visibilitychange', onVisible));
  }
}
