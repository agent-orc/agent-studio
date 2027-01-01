import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';

@Component({
  selector: 'app-environment-proposal-paths',
  standalone: true,
  templateUrl: './environment-proposal-paths.html',
  styleUrl: './environment-proposal-paths.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class EnvironmentProposalPathsComponent {
  readonly paths = input<readonly string[]>();
  readonly rows = computed(() => (this.paths() ?? []).map(path => ({
    path, segments: path.split(/(?<=\/)/),
  })));
}
