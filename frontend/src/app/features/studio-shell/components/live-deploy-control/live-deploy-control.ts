import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, output } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { catchError, of } from 'rxjs';

interface RunningBuild {
  tag: string;
  commit: string;
  legacy: boolean;
}

@Component({
  selector: 'app-live-deploy-control',
  imports: [AppTooltipDirective, StatusIndicatorComponent],
  templateUrl: './live-deploy-control.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class LiveDeployControlComponent {
  readonly deliveryOpened = output<void>();
  private readonly build = toSignal(inject(HttpClient).get<RunningBuild>('/api/system/about').pipe(
    catchError(() => of(null)),
  ));
  protected readonly label = computed(() => {
    const build = this.build();
    return build?.legacy === false && build.tag && /^[\da-f]{7,40}$/i.test(build.commit)
      ? `Live ${build.tag} · ${build.commit.slice(0, 9)}`
      : null;
  });
}
