import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom, type Observable } from 'rxjs';
import { PICTURE_SETS } from '../../../../domain/team/team-presentation';
import { loadPeople, type PeopleStyle } from '../../../member-pictures/lazy';
import { draftKey, hasSuggestions, publishedTeam, setOf, startDraft, withSet, withVersion, type LookDefinition, type LookDraft, type MemberDraft } from '../models/look-draft';
import type { SampleResult } from '../models/look-samples';
import { lookMembers, type LookTeam, type LookTeamState, type LookVersion } from '../models/look-team';
import { alikePairs, drawPicture, isStored, pictureKey, type People, type Picture, type PictureRecipe } from '../models/member-picture-choice';

interface Issue { readonly severity: string; readonly code: string; readonly message: string }

/** Reads what a refusal says; the server names the reason as a code. */
export function refusalOf(error: unknown): { readonly code: string | null; readonly message: string | null; readonly issues: readonly Issue[] } {
  const body = error instanceof HttpErrorResponse ? error.error as { error?: unknown; message?: unknown; issues?: unknown } | null : null;
  return {
    code: typeof body?.error === 'string' ? body.error : null,
    message: typeof body?.message === 'string' ? body.message : null,
    issues: Array.isArray(body?.issues) ? (body.issues as Issue[]).filter(issue => issue.severity === 'error') : [],
  };
}

/** The lowercase SHA-256 of a text, the name of a stored picture. */
async function sha256(text: string): Promise<string> {
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(text));
  return [...new Uint8Array(digest)].map(byte => byte.toString(16).padStart(2, '0')).join('');
}

const asImage = (svg: string) => `data:image/svg+xml,${encodeURIComponent(svg)}`;

/**
 * The draft of look and voice for one team. It writes only in `save`: the new pictures first,
 * then the team file once. Every other method changes the draft in memory.
 */
@Injectable()
export class LookService {
  private readonly http = inject(HttpClient);
  /** Drawing a face takes some time, and a slider of the tone redraws the page. */
  private readonly images = new Map<string, string>();
  /** Counts the loads, so that a late answer of another team is dropped. */
  private loads = 0;
  /** A drawing set can finish loading after a new choice or a replacement draft. */
  private pictureChoice = 0;

  readonly team = signal<LookTeam | null>(null);
  readonly status = signal<'loading' | 'failed' | 'ready'>('loading');
  private readonly state = signal<LookTeamState | null>(null);
  private readonly people = signal<People | null>(null);
  private readonly start = signal<LookDraft | null>(null);
  readonly draft = signal<LookDraft | null>(null);
  /** Counts how often the draft was replaced as a whole. */
  readonly replaced = signal(0);

  readonly saving = signal(false);
  readonly saved = signal(false);
  readonly problem = signal<string | null>(null);
  /** Somebody else published the team after this page read it. */
  readonly conflict = signal(false);
  /** The server refused the save because this installation does not write look and voice. */
  private readonly refusedOff = signal(false);

  readonly members = computed(() => {
    const state = this.state();
    return state ? lookMembers(state) : [];
  });
  readonly roles = computed(() => this.state()?.roles ?? []);
  readonly savesOff = computed(() => this.refusedOff() || this.state()?.savesPresentation === false);
  readonly changed = computed(() => {
    const [draft, start] = [this.draft(), this.start()];
    return !!draft && !!start && draft !== start && draftKey(draft) !== draftKey(start);
  });
  /** There is something the team file does not have: a change, or a suggestion for a missing value. */
  readonly unsaved = computed(() => {
    const state = this.state();
    return this.changed() || !!state && hasSuggestions(state.definition, this.members());
  });
  /** What the set People can be made of, once it was opened. */
  readonly choices = computed(() => this.people()?.STYLE_CHOICES ?? null);

  private readonly shown = computed(() => {
    const draft = this.draft();
    return { set: draft?.set ?? '', people: draft?.people ?? null, pictures: this.members().map(member => draft!.members[member.id].pictures[draft!.set]) };
  }, { equal: (a, b) => JSON.stringify(a) === JSON.stringify(b) });
  /** Pairs of members, by name, whose pictures look alike at the size of the chat. */
  readonly alike = computed(() => {
    const { pictures, people } = this.shown();
    const members = this.members();
    return alikePairs(pictures, people!, this.people()).map(([first, second]) => [members[first], members[second]] as const);
  });

  async load(team: LookTeam): Promise<void> {
    const load = ++this.loads;
    this.pictureChoice++;
    this.team.set(team);
    this.status.set('loading');
    this.state.set(null);
    this.draft.set(null);
    this.start.set(null);
    for (const flag of [this.conflict, this.refusedOff, this.saved]) flag.set(false);
    this.problem.set(null);
    try {
      const state = await firstValueFrom(this.http.post<LookTeamState>(`${team.root}/load`, null));
      if (!Array.isArray(state?.definition?.members) || !Array.isArray(state.members)) throw new Error('The answer holds no team.');
      const set = setOf(state.definition, PICTURE_SETS);
      await this.open(set);
      if (load !== this.loads) return;
      const draft = startDraft(state.definition, lookMembers(state), set, this.people());
      this.state.set({ ...state, roles: Array.isArray(state.roles) ? state.roles : [] });
      this.start.set(draft);
      this.replace(draft);
      this.status.set('ready');
    } catch {
      if (load === this.loads) this.status.set('failed');
    }
  }

  async chooseSet(set: string): Promise<void> {
    if (!await this.tryOpen(set)) return;
    this.edit(draft => withSet(draft, this.members(), set, this.people()));
  }

  choosePeople(change: Partial<PeopleStyle>): void {
    this.edit(draft => draft.people ? { ...draft, people: { ...draft.people, ...change } } : draft);
  }

  choosePicture(member: string, picture: PictureRecipe): void {
    this.edit(draft => ({ ...draft, members: { ...draft.members,
      [member]: { ...draft.members[member], pictures: { ...draft.members[member].pictures, [draft.set]: picture } } } }));
  }

  changeMember(member: string, change: Partial<Pick<MemberDraft, 'line' | 'tone' | 'habit' | 'answerLength' | 'speech'>>): void {
    this.edit(draft => ({ ...draft, members: { ...draft.members, [member]: { ...draft.members[member], ...change } } }));
  }

  discard(): void {
    const start = this.start();
    if (!start || this.saving()) return;
    this.problem.set(null);
    this.saved.set(false);
    this.replace(start);
  }

  /** Puts an earlier version into the draft; it applies after "Save" only. */
  async useVersion(version: LookVersion): Promise<boolean> {
    const team = this.state()!.definition;
    const set = setOf({ presentationStyle: version.style ?? team.presentationStyle }, PICTURE_SETS);
    if (!await this.tryOpen(set)) return false;
    this.edit(draft => withVersion(draft, version, team, this.members(), set, this.people()));
    this.replaced.update(count => count + 1);
    return true;
  }

  async versions(): Promise<readonly LookVersion[]> {
    const answer = await firstValueFrom(this.http.post<{ versions: LookVersion[] }>(`${this.team()!.root}/presentation/versions`, null));
    if (!Array.isArray(answer?.versions)) throw new Error('The answer holds no versions.');
    return answer.versions;
  }

  /** The style text the team file has for a member; empty without one. */
  storedVoice(member: string): string {
    return this.state()?.definition.memberSettings?.[member]?.presentation?.voice ?? '';
  }

  /** Six example answers of a member: in the stored tone and with this style text. It writes nothing. */
  samples(member: string, voice: string): Observable<SampleResult> {
    const { id, workspaceId } = this.team()!;
    return this.http.post<SampleResult>(`/api/workspaces/${encodeURIComponent(workspaceId)}/team-members/${encodeURIComponent(member)}/presentation/samples`,
      { voice, ...(id === workspaceId ? {} : { projectId: id }) });
  }

  async save(): Promise<void> {
    const [team, state, draft] = [this.team(), this.state(), this.draft()];
    if (!team || !state || !draft || this.saving() || this.savesOff()) return;
    this.saving.set(true);
    this.saved.set(false);
    this.problem.set(null);
    const load = this.loads;
    try {
      const portraits = await this.storePictures(team, state.definition, draft);
      const definition = publishedTeam(state.definition, draft, member => portraits.get(member)!);
      const { version } = await firstValueFrom(this.http.post<{ version: string }>(`${team.root}/publish`,
        { definition, baseVersion: state.version, reason: 'Changed look and voice.' }));
      if (load !== this.loads) return;
      this.state.set({ ...state, definition, version });
      this.start.set(draft);
      this.conflict.set(false);
      this.saved.set(true);
    } catch (error) {
      if (load === this.loads) this.refused(error);
    } finally {
      this.saving.set(false);
    }
  }

  /** The picture as an address for `<img>`; a stored one comes from the server. */
  image(picture: Picture): string {
    if (isStored(picture)) return this.portraitUrl(picture.stored);
    const style = this.draft()?.people ?? null;
    const key = pictureKey(picture) + (picture.set === 'people' ? JSON.stringify(style) : '');
    let image = this.images.get(key);
    if (!image) {
      if (this.images.size > 500) this.images.clear();
      this.images.set(key, image = asImage(drawPicture(picture, style!, this.people())));
    }
    return image;
  }

  portraitUrl(sha: string): string {
    return `/api/workspaces/${encodeURIComponent(this.team()!.workspaceId)}/portraits/${sha}`;
  }

  /** The module of the set People for the pure functions; null until it was opened. */
  peopleModule(): People | null {
    return this.people();
  }

  private edit(change: (draft: LookDraft) => LookDraft): void {
    this.saved.set(false);
    this.draft.update(draft => draft && change(draft));
  }

  private replace(draft: LookDraft): void {
    this.pictureChoice++;
    this.draft.set(draft);
    this.replaced.update(count => count + 1);
  }

  private async open(set: string): Promise<void> {
    if (set === 'people' && !this.people()) this.people.set(await loadPeople());
  }

  private async tryOpen(set: string): Promise<boolean> {
    const choice = ++this.pictureChoice;
    try {
      await this.open(set);
      return choice === this.pictureChoice;
    } catch {
      if (choice === this.pictureChoice) this.problem.set('The drawings of people could not be loaded. Try again.');
      return false;
    }
  }

  /** Stores the pictures the team file does not name yet; the same picture again changes nothing on the server. */
  private async storePictures(team: LookTeam, stored: LookDefinition, draft: LookDraft): Promise<ReadonlyMap<string, string>> {
    const known = new Set(Object.values(stored.memberSettings ?? {}).map(settings => settings.presentation?.portrait));
    const portraits = new Map<string, string>();
    for (const [id, member] of Object.entries(draft.members)) {
      const picture = member.pictures[draft.set];
      if (isStored(picture)) {
        portraits.set(id, picture.stored);
        continue;
      }
      const svg = drawPicture(picture, draft.people!, this.people());
      const name = await sha256(svg);
      if (!known.has(name)) {
        await firstValueFrom(this.http.put(`/api/workspaces/${encodeURIComponent(team.workspaceId)}/portraits/${name}`, svg,
          { headers: { 'Content-Type': 'image/svg+xml' } }));
        known.add(name);
      }
      portraits.set(id, name);
    }
    return portraits;
  }

  private refused(error: unknown): void {
    const { code, message, issues } = refusalOf(error);
    if (code === 'team-version-changed') this.conflict.set(true);
    else if (code === 'presentation-off' || issues.some(issue => issue.code === 'presentation-off')) this.refusedOff.set(true);
    else this.problem.set(`The team was not saved. ${issues[0]?.message ?? message ?? 'Try again.'} Your draft is still here.`);
  }
}
