import { afterEach, describe, expect, it } from 'vitest';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { By } from '@angular/platform-browser';
import {
  ChangeDetectionStrategy,
  Component,
  provideZonelessChangeDetection,
  signal,
} from '@angular/core';
import { ConversationViewComponent } from 'coding-agent-chat/conversation';
import type { ConversationEvent, RawLineRange, SystemStatusEvent } from 'coding-agent-chat/core';
import type { CliOutputLine } from '../../../../models/task.model';
import { ActivityEventPresentationDirective } from './activity-event-presentation.directive';
import { presentActivityEvents } from './activity-event-presentation';
import { projectStructuredActivityContent } from './structured-activity-projection';

@Component({
  selector: 'app-activity-event-presentation-directive-host',
  standalone: true,
  imports: [ConversationViewComponent, ActivityEventPresentationDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './activity-event-presentation-directive-host.spec.html',
})
class ActivityEventPresentationDirectiveHost {
  readonly events = signal<ConversationEvent[]>([]);
}

function runnerStatus(id: string, label: string, start: number): SystemStatusEvent {
  return {
    id,
    kind: 'system.status',
    timestamp: `2026-07-11T10:00:0${start}Z`,
    rawRange: { source: 'AGT-2814', start, end: start },
    category: 'runner',
    severity: 'info',
    label,
    explanation: `${label} detail`,
  };
}

async function renderHost(
  events: ConversationEvent[],
): Promise<ComponentFixture<ActivityEventPresentationDirectiveHost>> {
  await TestBed.configureTestingModule({
    imports: [ActivityEventPresentationDirectiveHost],
    providers: [provideZonelessChangeDetection()],
  }).compileComponents();
  const fixture = TestBed.createComponent(ActivityEventPresentationDirectiveHost);
  fixture.componentInstance.events.set(events);
  fixture.detectChanges();
  return fixture;
}

afterEach(() => {
  TestBed.resetTestingModule();
});

/**
 * DOM-level sibling of the "runner status grouping" projection specs in
 * activity-event-presentation.spec.ts. Those specs pin the data shape
 * (`runnerGroupRows`); these pin that the compatibility directive actually
 * wires that shape into the DOM the library renders - a run of consecutive
 * "RUNNER"-labelled rows collapses into one heading with a single trace
 * affordance and the per-fact breakdown nested behind one disclosure,
 * instead of the library repeating one `<li>` (and one "trace" button) per
 * fact.
 */
describe('ActivityEventPresentationDirective — runner-group rendering', () => {
  it('renders a run of consecutive runner rows as exactly one grouped row with a count label', async () => {
    const raw = [
      runnerStatus('r1', 'Runner ready', 1),
      runnerStatus('r2', 'Runner started', 2),
      runnerStatus('r3', 'Runner config', 3),
      runnerStatus('r4', 'Runner finished', 4),
    ];
    const events = presentActivityEvents(raw, 'AGT-2814', null);
    const fixture = await renderHost(events);
    const host: HTMLElement = fixture.nativeElement;

    const rows = host.querySelectorAll<HTMLElement>(
      '[data-testid="conversation-system-status"][data-category="runner-group"]',
    );
    expect(rows).toHaveLength(1);

    const row = rows[0];
    expect(row.querySelector('.status-row__chip')?.textContent).toBe('Runner');
    expect(row.querySelector('.status-row__text')?.textContent).toBe('4 updates');
    fixture.destroy();
  });

  it('nests the per-row breakdown behind a single disclosure', async () => {
    const raw = [
      runnerStatus('r1', 'Runner ready', 1),
      runnerStatus('r2', 'Runner started', 2),
      runnerStatus('r3', 'Runner config', 3),
    ];
    const events = presentActivityEvents(raw, 'AGT-2814', null);
    const fixture = await renderHost(events);
    const host: HTMLElement = fixture.nativeElement;

    const row = host.querySelector<HTMLElement>(
      '[data-testid="conversation-system-status"][data-category="runner-group"]',
    );
    expect(row).toBeTruthy();

    // The breakdown is not visible directly on the row - it lives inside a
    // <details> disclosure that starts collapsed.
    const detail = row!.querySelector<HTMLDetailsElement>('[data-testid="runner-group-detail"]');
    expect(detail).toBeTruthy();
    expect(detail!.open).toBe(false);

    const list = detail!.querySelector<HTMLElement>('[data-testid="runner-group-rows"]');
    expect(list).toBeTruthy();
    const labels = Array.from(list!.querySelectorAll('dt')).map((el) => el.textContent);
    expect(labels).toEqual(['Runner ready', 'Runner started', 'Runner config']);
    const explanations = Array.from(list!.querySelectorAll('[data-testid="runner-group-row-explanation"]')).map((el) => el.textContent);
    expect(explanations).toEqual([
      'Runner ready detail',
      'Runner started detail',
      'Runner config detail',
    ]);
    fixture.destroy();
  });

  it('renders exactly one trace affordance for the whole group, not one per collapsed row', async () => {
    const raw = [
      runnerStatus('r1', 'Runner ready', 1),
      runnerStatus('r2', 'Runner started', 2),
      runnerStatus('r3', 'Runner config', 3),
      runnerStatus('r4', 'Runner finished', 4),
    ];
    const events = presentActivityEvents(raw, 'AGT-2814', null);
    const fixture = await renderHost(events);
    const host: HTMLElement = fixture.nativeElement;

    const row = host.querySelector<HTMLElement>(
      '[data-testid="conversation-system-status"][data-category="runner-group"]',
    );
    expect(row).toBeTruthy();
    const traceButtons = row!.querySelectorAll('[data-testid="conversation-status-open-trace"]');
    expect(traceButtons).toHaveLength(1);

    // No leftover ungrouped runner rows sitting next to the group.
    const allStatusRows = host.querySelectorAll('[data-testid="conversation-system-status"]');
    expect(allStatusRows).toHaveLength(1);
    fixture.destroy();
  });

  it('leaves a lone runner fact rendered as an ordinary ungrouped row', async () => {
    const events = presentActivityEvents([runnerStatus('r1', 'Runner ready', 1)], 'AGT-2814', null);
    const fixture = await renderHost(events);
    const host: HTMLElement = fixture.nativeElement;

    const groups = host.querySelectorAll('[data-category="runner-group"]');
    expect(groups).toHaveLength(0);
    const rows = host.querySelectorAll('[data-testid="conversation-system-status"][data-category="runner"]');
    expect(rows).toHaveLength(1);
    expect(rows[0].querySelectorAll('[data-testid="conversation-status-open-trace"]')).toHaveLength(1);
    fixture.destroy();
  });

  it('names every runner fact from real runner lines and gives each nested row its own trace', async () => {
    // Fixed clock: the real AGT-2814 cli-output.log lines from 06:12:33-34.
    const at = (index: number) => new Date(Date.UTC(2026, 9, 12, 6, 12, 33, index * 100)).toISOString();
    const lines: CliOutputLine[] = [
      "[runner] working tree ready on branch 'develop'",
      '[runner] server-composed mode framing + results-dir context + remote-completion-protocol appended to task prompt',
      '[runner] spec cli=claude model=claude-sonnet-5 thinking=medium permission=yolo context=clean source=card',
      '[runner] engine=car cli=claude model=claude-sonnet-5 thinking=medium permission=yolo context=clean',
      "[runner] clean-context seeded task home '/home/agent/x'",
      '[runner] Started claude CLI (PID 870444), model=claude-sonnet-5, thinking=medium',
    ].map((text, index) => ({ timestamp: at(index), stream: 'system', text }));

    const projected = projectStructuredActivityContent(lines, 'AGT-2814').events;
    const fixture = await renderHost(presentActivityEvents(projected, 'AGT-2814', null));
    const host: HTMLElement = fixture.nativeElement;

    const groups = host.querySelectorAll<HTMLElement>(
      '[data-testid="conversation-system-status"][data-category="runner-group"]',
    );
    expect(groups).toHaveLength(1);
    expect(host.querySelectorAll('[data-testid="conversation-system-status"]')).toHaveLength(1);
    const group = groups[0];
    expect(group.querySelector('.status-row__chip')?.textContent).toBe('Runner');
    expect(group.querySelectorAll('[data-testid="conversation-status-open-trace"]')).toHaveLength(1);

    const list = group.querySelector<HTMLElement>('[data-testid="runner-group-rows"]')!;
    const labels = Array.from(list.querySelectorAll('dt')).map((el) => el.textContent);
    expect(labels).toEqual([
      'Runner ready',
      'Framing',
      'Runner config',
      'Engine',
      'Clean context',
      'CLI started',
    ]);
    expect(new Set(labels).size).toBe(6);
    expect(labels).not.toContain('Runner');

    const view = fixture.debugElement.query(By.directive(ConversationViewComponent))
      .componentInstance as ConversationViewComponent;
    const opened: (RawLineRange | null)[] = [];
    view.openTrace.subscribe((range) => opened.push(range));
    const rowTraces = list.querySelectorAll<HTMLButtonElement>('[data-testid="runner-group-row-trace"]');
    expect(rowTraces).toHaveLength(6);
    const trace = rowTraces[0];
    expect(trace.hasAttribute('title')).toBe(false);
    trace.focus();
    const hint = document.querySelector<HTMLElement>('[role="tooltip"]');
    expect(hint?.textContent).toContain('Open Trace mode');
    trace.blur();
    expect(hint?.style.visibility).toBe('hidden');
    expect(rowTraces[4].getAttribute('aria-label')).toBe('Open Clean context in Trace mode');
    rowTraces.forEach((button) => button.click());
    expect(opened).toEqual([1, 2, 3, 4, 5, 6].map((line) => ({ source: 'AGT-2814', start: line, end: line })));
    fixture.destroy();
  });

  // Fixed clock: line shapes of a follow-up run (clean-context reused,
  // claimed follow-up) and of a run tail (provider-auth, build server,
  // worker envelope) as the runner emits them.
  const realRunnerGroups: { name: string; lines: string[]; labels: string[] }[] = [
    {
      name: 'follow-up start-up',
      lines: [
        "[runner] working tree ready on branch 'runner/agent-runner-01/AGT-2814'",
        '[runner] repository has no .agent-studio/project.yml; compatibility preparation remains active',
        "[runner] claimed follow-up claim=32df22be mode=extend hash=32df22bedfaa7f54 delivered as this run's prompt",
        '[runner] engine=car cli=claude model=claude-opus-5-5 thinking=medium permission=yolo context=clean',
        "[runner] clean-context reused task home '/home/agent/.local/state/agent-studio/clean-context/claude/56716d68'",
      ],
      labels: ['Runner ready', 'Prepare', 'Framing', 'Engine', 'Clean context'],
    },
    {
      name: 'run tail',
      lines: [
        '[runner] provider-auth state=retrying provider=claude; last-good capability retained',
        '[runner] dotnet build-server shutdown unavailable: No such file or directory',
        '[runner] worker-envelope attempt=att-7 applied=no cores=16 slots=4 coresPerSlot=4.00 cpuQuota=400% cpuWeight=100 tasksMax=4096; no per-worker cgroup on this host, so CPU seconds and peak tasks were not measured',
      ],
      labels: ['Provider auth', 'Build server', 'Worker envelope'],
    },
  ];

  for (const run of realRunnerGroups) {
    it(`names every ${run.name} runner fact from real runner lines, never the bare Runner`, async () => {
      const at = (index: number) => new Date(Date.UTC(2026, 9, 13, 1, 50, 0, index * 100)).toISOString();
      const lines: CliOutputLine[] = run.lines.map((text, index) => ({ timestamp: at(index), stream: 'system', text }));
      const projected = projectStructuredActivityContent(lines, 'AGT-2814').events;
      const fixture = await renderHost(presentActivityEvents(projected, 'AGT-2814', null));
      const host: HTMLElement = fixture.nativeElement;

      const groups = host.querySelectorAll<HTMLElement>('[data-category="runner-group"]');
      expect(groups).toHaveLength(1);
      expect(groups[0].querySelector('.status-row__chip')?.textContent).toBe('Runner');
      const list = groups[0].querySelector<HTMLElement>('[data-testid="runner-group-rows"]')!;
      const labels = Array.from(list.querySelectorAll('dt')).map((el) => el.textContent);
      expect(labels).toEqual(run.labels);
      expect(labels).not.toContain('Runner');
      expect(list.querySelectorAll('[data-testid="runner-group-row-trace"]')).toHaveLength(run.labels.length);
      fixture.destroy();
    });
  }
});
