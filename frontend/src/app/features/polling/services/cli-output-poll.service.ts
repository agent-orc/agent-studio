import { Injectable, OnDestroy, computed, signal, inject } from '@angular/core';
import { CliExecution, CliOutputDelta, CliOutputLine } from '../../../models/task.model';
import { TaskService } from '../../../services/task.service';
import { TaskSectionAccessService } from '../../../services/task-section-access.service';

interface TaskRef {
  id: string;
  watchPath: string;
}

/**
 * Owns the live-CLI side of the job-detail view: the rolling output
 * buffer, the elapsed-time ticker, and the output-poll loop. The
 * component supplies the current job (via setJob) and the methods
 * below; the service drives all timers + signals from there.
 *
 * Provided locally on TaskDetailComponent so each detail instance has
 * its own state and timers.
 */
/**
 * Cycle 4 bounded buffer: the polled output is capped at the last
 * MAX_RENDERED_LINES entries before we stash it into the signal. The full
 * log stays on disk (cli-output.log); the browser holds only what the
 * activity-log can reasonably render. A long-running job that emits 50k
 * lines used to balloon the JS heap with every poll because we set the
 * full buffer back into a signal that change detection traversed on every
 * tick. With the cap, the heap stays bounded and Angular's render cost
 * stops growing with run duration. The boundary is generous (2000 entries
 * is roughly 200 KB of plain text - still scrollable in the activity log)
 * but tight enough that an hours-long run cannot OOM the tab.
 */
const MAX_RENDERED_LINES = 2000;

function capLines(lines: CliOutputLine[]): CliOutputLine[] {
  if (lines.length <= MAX_RENDERED_LINES) return lines;
  // Drop the oldest entries; the activity log shows newest at the bottom,
  // so the cap takes the tail. The user can still scroll the log up to
  // the trim boundary; the bounded durable tail lives on disk in
  // cli-output.log, with one preceding segment in cli-output.log.1.
  return lines.slice(-MAX_RENDERED_LINES);
}

const POLL_INTERVAL_MS = 2000;
/** New lines make the page prepare its whole log again, so a long one is read less often. */
const LONG_LOG_POLL_INTERVAL_MS = 5000;
const LONG_LOG_LINES = 500;

/** Compares from the tail, where a grown or rolled log differs first. */
function sameLines(a: CliOutputLine[], b: CliOutputLine[]): boolean {
  if (a === b) return true;
  if (a.length !== b.length) return false;
  for (let i = a.length - 1; i >= 0; i--) {
    if (a[i].text !== b[i].text || a[i].timestamp !== b[i].timestamp || a[i].stream !== b[i].stream) return false;
  }
  return true;
}

@Injectable()
export class CliOutputPollService implements OnDestroy {
  private jobService = inject(TaskService);
  private readonly sectionAccess = inject(TaskSectionAccessService);

  /** A Product session is refused the CLI output; it never polls it. */
  canReadOutput(): boolean {
    return this.sectionAccess.canRead('output');
  }

  // The polled buffer is what GET /api/tasks/{id}/output returned so far — it's
  // the authoritative server state. We keep it separate from the optimistic
  // echo buffer so a poll round-trip never wipes the user's just-typed
  // follow-up off the screen.
  // An answer with the same lines keeps the current array, so nothing that
  // derives from the log runs again while no new line arrives.
  private readonly polledOutput = signal<CliOutputLine[]>([], { equal: sameLines });
  private readonly trimmed = signal(0);
  /** Lines of the log that stand before the kept buffer; run line numbers count from the whole log. */
  readonly trimmedLines = this.trimmed.asReadonly();
  /** The server's name for the end of `polledOutput`; null asks for the whole output. */
  private outputPosition: string | null = null;
  private readonly pendingUserLines = signal<CliOutputLine[]>([]);

  readonly output = computed<CliOutputLine[]>(() => {
    const polled = this.polledOutput();
    const pending = this.pendingUserLines();
    if (pending.length === 0) return polled;
    // Drop pending lines whose text already appears as a [user]-stream entry
    // in the polled output — that means the backend has persisted our optimistic
    // line and we'd otherwise show a duplicate.
    const persisted = new Set(polled.filter((l) => l.stream === 'user').map((l) => l.text));
    const stillPending = pending.filter((l) => !persisted.has(l.text));
    if (stillPending.length === 0) return polled;
    return [...polled, ...stillPending];
  });

  readonly isRunning = signal(false);
  readonly startedAt = signal<Date | null>(null);
  readonly elapsedTime = signal('');

  private elapsedTimer: ReturnType<typeof setInterval> | null = null;
  private pollGeneration = 0;
  private pollTimeout: ReturnType<typeof setTimeout> | null = null;
  private currentJob: TaskRef | null = null;

  setJob(job: TaskRef | null): void {
    this.currentJob = job;
  }

  /** Reset all per-job state — call when switching to a different job. */
  resetForJobSwitch(): void {
    this.clearPolledOutput();
    this.pendingUserLines.set([]);
    this.isRunning.set(false);
    this.startedAt.set(null);
    this.elapsedTime.set('0s');
    this.clearPollTimer();
    this.clearElapsedTimer();
  }

  /** Mirror an incoming CliExecution snapshot into running/started state. */
  applyExecution(execution: CliExecution | null): void {
    if (!execution) return;
    if (execution.status === 'running') {
      this.isRunning.set(true);
      this.startedAt.set(new Date(execution.startedAt));
      if (!this.elapsedTimer) this.startElapsedTimer();
      return;
    }
    this.isRunning.set(false);
    this.clearElapsedTimer();
  }

  /** Begin a fresh run with a known startedAt — clears the buffer first. */
  beginRun(startedAt: Date): void {
    this.isRunning.set(true);
    this.startedAt.set(startedAt);
    this.clearPolledOutput();
    this.pendingUserLines.set([]);
    this.clearPollTimer();
    this.startElapsedTimer();
    this.startPolling();
  }

  /** Resume an existing session — keeps the buffer intact so the log accumulates. */
  beginContinuation(startedAt: Date): void {
    this.isRunning.set(true);
    this.startedAt.set(startedAt);
    this.clearPollTimer();
    this.startElapsedTimer();
    this.startPolling();
  }

  /**
   * Optimistically append a user-typed follow-up to the activity log so it
   * shows up the instant the user clicks Send — without waiting 1-2 s for the
   * next poll. The line lives in a separate "pending" buffer that the polled
   * output never wipes; once the backend persists the same prompt to
   * cli-output.log (TaskRunnerService.AppendUserPromptToCliLog) the polled
   * output contains a matching [user]-stream line and the dedupe in
   * <c>output()</c> drops the pending copy. Net effect: the user sees their
   * message instantly and exactly once.
   */
  appendOptimisticUserMessage(text: string): void {
    const trimmed = (text ?? '').trim();
    if (!trimmed) return;
    const now = new Date().toISOString();
    const oneLine = trimmed.replace(/[\r\n]+/g, ' ');
    this.pendingUserLines.update((lines) => [
      ...lines,
      { timestamp: now, stream: 'user', text: oneLine },
    ]);
  }

  /** Halt timers and polling without resetting buffers — used by Stop. */
  stop(): void {
    this.isRunning.set(false);
    this.clearPollTimer();
    this.clearElapsedTimer();
  }

  /**
   * Start polling the output endpoint if not already running. Public
   * because the detail-effect calls it whenever the loaded job is
   * already in `running` state.
   */
  startPolling(): void {
    if (this.pollTimeout || !this.canReadOutput()) return;
    const generation = this.pollGeneration;
    const poll = () => {
      const job = this.currentJob;
      if (generation !== this.pollGeneration || !job) return;
      // Cycle 3: skip the fetch (but keep the timer) when the tab is
      // backgrounded - re-arm so we resume cleanly when the user comes
      // back, without burning a request per interval for a buffer nobody
      // is reading right now.
      if (typeof document !== 'undefined' && document.hidden) {
        this.pollTimeout = setTimeout(poll, POLL_INTERVAL_MS);
        return;
      }
      // The run ended since the last read: read once more for the lines it
      // wrote in between, then let the loop end.
      const lastRead = !this.isRunning();
      const position = this.outputPosition;
      this.jobService.getJobOutputAfter(job.id, job.watchPath, position).subscribe({
        next: (answer) => {
          if (generation !== this.pollGeneration) return;
          // Another answer moved the buffer on while this one travelled, so its
          // lines no longer follow the buffer; the next poll asks again.
          const overtaken = position !== this.outputPosition;
          if (!overtaken) this.applyOutput(answer);
          const interval = this.polledOutput().length >= LONG_LOG_LINES ? LONG_LOG_POLL_INTERVAL_MS : POLL_INTERVAL_MS;
          this.pollTimeout = lastRead && !overtaken && !this.isRunning() ? null : setTimeout(poll, interval);
        },
        error: () => {
          if (generation !== this.pollGeneration) return;
          this.pollTimeout = lastRead && !this.isRunning() ? null : setTimeout(poll, 5000);
        },
      });
    };
    this.pollTimeout = setTimeout(poll, 1000);
  }

  /** Whether the output buffer is currently being polled. */
  isPolling(): boolean {
    return this.pollTimeout !== null;
  }

  /** Hydrate the buffer from a prior run's logs (called by detail-effect). */
  hydrateOutput(output: CliOutputDelta, execStartedAt?: string | null): void {
    if (output.lines.length === 0) return;
    this.applyOutput(output);
    if (!this.startedAt() && execStartedAt) {
      this.startedAt.set(new Date(execStartedAt));
    }
    if (!this.elapsedTimer && this.isRunning()) {
      this.startElapsedTimer();
    }
  }

  private applyOutput({ startOver, position, lines }: CliOutputDelta): void {
    this.outputPosition = position;
    // An empty answer must not notify the readers of the buffer.
    if (lines.length === 0 && (!startOver || this.polledOutput().length === 0)) return;
    const known = startOver ? lines : [...this.polledOutput(), ...lines];
    const kept = capLines(known);
    this.trimmed.update((before) => (startOver ? 0 : before) + known.length - kept.length);
    this.polledOutput.set(kept);
  }

  private clearPolledOutput(): void {
    this.polledOutput.set([]);
    this.trimmed.set(0);
    this.outputPosition = null;
  }

  private startElapsedTimer(): void {
    this.clearElapsedTimer();
    this.updateElapsed();
    this.elapsedTimer = setInterval(() => this.updateElapsed(), 1000);
  }

  private updateElapsed(): void {
    const start = this.startedAt();
    if (!start) {
      this.elapsedTime.set('0s');
      return;
    }
    const secs = Math.floor((Date.now() - start.getTime()) / 1000);
    if (secs < 60) this.elapsedTime.set(`${secs}s`);
    else if (secs < 3600) this.elapsedTime.set(`${Math.floor(secs / 60)}m ${secs % 60}s`);
    else this.elapsedTime.set(`${Math.floor(secs / 3600)}h ${Math.floor((secs % 3600) / 60)}m`);
  }

  private clearPollTimer(): void {
    // A read already in flight must not repopulate the buffer or rearm this loop.
    this.pollGeneration += 1;
    if (this.pollTimeout) {
      clearTimeout(this.pollTimeout);
      this.pollTimeout = null;
    }
  }

  private clearElapsedTimer(): void {
    if (this.elapsedTimer) {
      clearInterval(this.elapsedTimer);
      this.elapsedTimer = null;
    }
  }

  ngOnDestroy(): void {
    this.stop();
  }
}
