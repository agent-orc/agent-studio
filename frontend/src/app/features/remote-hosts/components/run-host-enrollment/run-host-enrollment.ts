import { ChangeDetectionStrategy, Component, OnInit, inject, output, signal } from '@angular/core';
import { AccessService, runHostRequestCommand } from '../../../access';

/** Prepares a deploy role command the operator runs on the host. */
@Component({
  selector: 'app-run-host-enrollment',
  standalone: true,
  templateUrl: './run-host-enrollment.html',
  styleUrl: './run-host-enrollment.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RunHostEnrollmentComponent implements OnInit {
  readonly access = inject(AccessService);
  readonly done = output<void>();
  readonly name = signal('run-host-1');
  readonly selected = signal<readonly string[]>([]);
  readonly command = signal<string | null>(null);

  ngOnInit(): void {
    if (this.access.state() === 'idle') void this.access.load();
  }

  toggle(project: string): void {
    const current = this.selected();
    this.selected.set(current.includes(project) ? current.filter(item => item !== project) : [...current, project]);
  }

  prepare(): void {
    const name = this.name().trim();
    if (!name || !this.selected().length) return;
    this.command.set(runHostRequestCommand(location.origin, name, this.selected()));
  }
}
