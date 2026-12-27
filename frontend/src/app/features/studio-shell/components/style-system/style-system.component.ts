import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui';
import { IconComponent } from '../../../../components/icon/icon.component';
import { ICON_NAMES } from '../../../../components/icon/icon-paths';

@Component({
  selector: 'app-style-system',
  imports: [IconComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './style-system.component.html',
  styleUrl: './style-system.component.scss',
})
export class StyleSystemComponent {
  readonly theme = input.required<'light' | 'dark'>();
  readonly previewTheme = output<void>();

  protected readonly tokens = [
    { name: 'Canvas', token: '--studio-bg-editor' },
    { name: 'Surface', token: '--studio-bg-surface' },
    { name: 'Subtle', token: '--studio-bg-elevated' },
    { name: 'Accent', token: '--studio-accent' },
    { name: 'Success', token: '--studio-status-success' },
    { name: 'Attention', token: '--studio-status-warning' },
    { name: 'Hold', token: '--studio-status-danger' },
    { name: 'Review', token: '--studio-status-info' },
    { name: 'Strong text', token: '--studio-fg-strong' },
  ];

  protected readonly badges: readonly { label: string; tone: StatusTone }[] = [
    { label: 'Ready / Verified', tone: 'success' },
    { label: 'Active / Attention', tone: 'warning' },
    { label: 'Review requested', tone: 'info' },
    { label: 'Escalated / Hold', tone: 'danger' },
    { label: 'Settled / Archive', tone: 'neutral' },
    { label: 'Running', tone: 'running' },
  ];

  protected readonly badgeForms = [
    { id: 'normal', name: 'Normal', compact: false, wrap: false },
    { id: 'normal-wrap', name: 'Normal, may wrap', compact: false, wrap: true },
    { id: 'compact', name: 'Compact', compact: true, wrap: false },
    { id: 'compact-wrap', name: 'Compact, may wrap', compact: true, wrap: true },
  ];

  protected readonly iconNames = ICON_NAMES;

  protected readonly documentTypes = ['Plan', 'Decision', 'Research', 'Guide', 'Story'];

  /** Increment 3 rule IDs and their corresponding Studio design checks. */
  protected readonly rules = [
    { id: 'R1', name: 'Left accents reserved for navigation', implementation: 'Only the active sidebar item uses a colored left marker.', check: 'Design lint (DR-1)' },
    { id: 'R2', name: 'Full-width operational views', implementation: 'Operational views use the available width.', check: 'Visual review (DR-13)' },
    { id: 'R3', name: 'Counts reconcile', implementation: 'A parent count equals the sum of its visible children.', check: 'Visual review (DR-14)' },
    { id: 'R4', name: 'Current attention and settled history', implementation: 'Active holds use an acute tone. Settled history uses neutral tones.', check: 'Visual review (DR-15)' },
    { id: 'R5', name: 'Light and dark parity', implementation: 'Shared theme tokens govern both appearances.', check: 'Visual review (DR-16)' },
    { id: 'R7', name: 'Flat administration', implementation: 'Rows use the available width and show each fact once.', check: 'Visual review (DR-18)' },
    { id: 'R8', name: 'Keyboard-safe scrolling', implementation: 'Scrollable panels contain their vertical scroll keys.', check: 'Visual review (DR-19)' },
    { id: 'R9', name: 'Shared lane presentation', implementation: 'One source defines lane names and semantic tones.', check: 'Structure lint (DR-6)' },
  ];
}
