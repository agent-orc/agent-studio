import { ChangeDetectionStrategy, Component, computed, inject, input, linkedSignal, output, signal } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { DialogComponent } from '@studio/ui/components/dialog/dialog.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { NowTickService } from '../../../../../../services/now-tick.service';
import { SubAppRouteService } from '../../../../services/sub-app-route.service';
import type { RoundProject } from '../../../models/round-project';
import { clock } from '../../../models/round-text';
import { reasonText } from '../../../models/round-page';
import { barOf, durationText, runOfToday, scaleOf, startedByText, tokenText, writes, type RunEntry } from '../../models/round-run';
import { loaded } from '../../models/setup-part';
import { RoundSetupService } from '../../services/round-setup.service';
import { SetupPartNoteComponent } from '../setup-part-note/setup-part-note';

/** A run that needs more tokens than the member has left this week, waiting for the Owner. */
interface OverLimit { readonly instanceId: string; readonly who: string; readonly needed: string; readonly left: string; readonly extra: string }

/** Who wrote when today, with which skills and tokens. One member can write again. */
@Component({
  selector: 'app-round-today',
  imports: [DialogComponent, PendingButtonDirective, SetupPartNoteComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-today.html',
  styleUrl: './round-today.scss',
})
export class RoundTodayComponent {
  private readonly route = inject(SubAppRouteService);
  private readonly now = inject(NowTickService).now;
  protected readonly setup = inject(RoundSetupService);

  readonly project = input.required<RoundProject>();
  /** Name of the skill that is open below. */
  readonly openSkill = input<string | null>(null);
  readonly skillChosen = output<string>();

  protected readonly today = computed(() => {
    const runs = loaded(this.setup.runs());
    return runs && runOfToday(runs, new Date(this.now()));
  });
  protected readonly started = computed(() => {
    const run = this.today()?.run;
    return run && `Started by ${run.startedBy.kind === 'schedule' ? 'the schedule' : startedByText(run)} at ${clock(new Date(run.startedAtUtc))}.`;
  });
  protected readonly scale = computed(() => {
    const today = this.today();
    return today && scaleOf(today.run, this.now());
  });
  protected readonly rows = computed(() => {
    const scale = this.scale();
    return scale ? this.today()!.entries.map(entry => this.row(entry, scale)) : [];
  });

  /** The member whose request is on its way. */
  protected readonly asked = signal<string | null>(null);
  protected readonly refused = signal<{ readonly instanceId: string; readonly sentence: string } | null>(null);
  private readonly projectId = computed(() => this.project().id);
  /** The question belongs to one project; another project closes it. */
  protected readonly over = linkedSignal<string, OverLimit | null>({ source: this.projectId, computation: () => null });

  protected async writeAgain(instanceId: string, who: string, allowOverLimit = false): Promise<void> {
    if (this.asked()) return;
    this.over.set(null);
    this.refused.set(null);
    this.asked.set(instanceId);
    const project = this.projectId();
    const answer = await this.setup.writeAgain(instanceId, allowOverLimit);
    this.asked.set(null);
    // The answer for the project shown before.
    if (this.projectId() !== project) return;
    if (answer.kind === 'refused') this.refused.set({ instanceId, sentence: answer.sentence });
    else if (answer.kind === 'over-limit') {
      this.over.set({
        instanceId, who, needed: answer.estimatedTokens.toLocaleString('en-US'),
        left: answer.tokensLeft.toLocaleString('en-US'),
        extra: (answer.estimatedTokens - answer.tokensLeft).toLocaleString('en-US'),
      });
    }
  }

  private row(entry: RunEntry, scale: NonNullable<ReturnType<typeof scaleOf>>) {
    const { member, again } = entry;
    const person = this.setup.people().find(candidate => candidate.role.id === member.roleId);
    const skills = loaded(this.setup.skills()) ?? [];
    // Before a session starts, its run does not name the skills yet.
    const names = member.skills.length ? member.skills : skills.filter(skill => skill.roleId === null || skill.roleId === member.roleId).map(skill => skill.name);
    const at = (utc: string) => clock(new Date(utc));
    const time = durationText(member.startedAtUtc, member.finishedAtUtc);
    const newest = again ?? member;
    return {
      id: member.instanceId, writes: writes(entry), waits: newest.state === 'waiting',
      name: person?.name ?? person?.role.title ?? member.roleId, title: person?.name ? person.role.title : null,
      picture: person?.picture ?? null, href: person ? this.route.href([this.project().segment, person.role.id]) : null,
      bar: barOf(member, scale, this.now()), time: member.state === 'running' ? 'Writing' : member.state === 'waiting' ? 'Waits' : time,
      spoken: member.startedAtUtc && member.finishedAtUtc ? `${at(member.startedAtUtc)} to ${at(member.finishedAtUtc)}` : null,
      chips: names.map(name => ({ name, known: skills.some(skill => skill.name === name) })),
      tokens: tokenText(member.tokens),
      failure: member.state === 'failed' ? reasonText(member.reason) : null,
      again: again?.finishedAtUtc && again.state === 'written' ? `Again ${at(again.finishedAtUtc)}, ${tokenText(again.tokens)}` : null,
      againFailure: again?.state === 'failed' ? reasonText(again.reason) : null,
    };
  }
}
