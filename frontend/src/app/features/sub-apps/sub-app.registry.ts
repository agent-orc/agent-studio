import type { Type } from '@angular/core';
import apps from './sub-apps.json';

interface SubAppBase {
  /** Address `#/apps/<id>` and key of stored choices; never changes. */
  readonly id: string;
  readonly name: string;
  /** Path data of the 24 px stroke icon (`viewBox="0 0 24 24"`). */
  readonly icon: readonly string[];
  /** Role or person who answers for the sub-app. */
  readonly owner: string;
  /** Day it was delivered, `YYYY-MM-DD`. */
  readonly since: string;
  /** Every route the sub-app reads, as `<METHOD> /api/...` templates; a POST here only reads. Empty while it reads nothing. */
  readonly reads: readonly string[];
  /** Every route that writes, as `<METHOD> /api/...` templates. Empty means read-only. */
  readonly actions: readonly string[];
  /** Whether the phone menu offers it. */
  readonly phone: boolean;
  readonly load: () => Promise<Type<unknown>>;
}

/**
 * One sub-app: another way to look at the same work, next to the normal
 * Studio pages. An experiment carries the day (`YYYY-MM-DD`) on which its
 * owner decides whether it stays; an adopted sub-app has none.
 */
export type SubAppManifest = SubAppBase & (
  | { readonly state: 'experiment'; readonly reviewOn: string }
  | { readonly state: 'adopted'; readonly reviewOn: null }
);

function registration(id: keyof typeof apps) {
  const app = apps[id];
  if (app.id !== id) throw new Error('The sub-app id must match its registration.');
  if (app.state === 'adopted') return { ...app, state: 'adopted', reviewOn: null } as const;
  if (app.state === 'experiment' && app.reviewOn) return { ...app, state: 'experiment' } as const;
  throw new Error('An experiment needs a review date.');
}

/** What Studio itself reads on every page, also while a sub-app is open. */
const STUDIO_READS: readonly string[] = [
  'GET /api/auth/status',
  'GET /api/v1/studio/auth/status',
  'GET /api/environment',
  'GET /api/operator/sub-apps/reviews',
  'GET /api/system/restart',
  // The state of the provider sign-ins, for operators.
  'GET /api/v1/management/remote-hosts',
  'GET /api/v1/management/links',
];

/** The registry behind the header menu, the phone menu, the addresses and the start choice. */
export const SUB_APPS: readonly SubAppManifest[] = [
  {
    ...registration('morning-round'),
    // Six dots in a circle, one per team member.
    icon: [
      'M10.4 5a1.6 1.6 0 1 0 3.2 0a1.6 1.6 0 1 0 -3.2 0',
      'M16.5 8.5a1.6 1.6 0 1 0 3.2 0a1.6 1.6 0 1 0 -3.2 0',
      'M16.5 15.5a1.6 1.6 0 1 0 3.2 0a1.6 1.6 0 1 0 -3.2 0',
      'M10.4 19a1.6 1.6 0 1 0 3.2 0a1.6 1.6 0 1 0 -3.2 0',
      'M4.3 15.5a1.6 1.6 0 1 0 3.2 0a1.6 1.6 0 1 0 -3.2 0',
      'M4.3 8.5a1.6 1.6 0 1 0 3.2 0a1.6 1.6 0 1 0 -3.2 0',
    ],
    reads: [
      ...STUDIO_READS,
      // The project list of the picker; which address answers depends on the server.
      'GET /api/v1/workspaces',
      'GET /api/workspaces',
      'GET /api/v1/projects',
      'GET /api/workspaces/{workspaceId}/team-members/instances',
      'GET /api/workspaces/{workspaceId}/team-members/reports',
      'GET /api/workspaces/{workspaceId}/portraits/{sha256}',
      'GET /api/operator/attention/brief',
      'GET /api/projects/{project}/deploy/deployments/page',
      'GET /api/projects/{project}/deploy/operations',
      'GET /api/projects/{project}/bugs',
      'GET /api/projects/{project}/cycle-time',
      'GET /api/usage/cockpit',
      // Whether the key for speech is stored; the answer never holds a value.
      'GET /api/secrets',
      // The texts, figures and charts of the round, its schedule, and the runs that wrote the texts.
      'GET /api/projects/{project}/morning-round',
      'GET /api/projects/{project}/morning-round/board',
      'GET /api/projects/{project}/morning-round/settings',
      'GET /api/projects/{project}/morning-round/runs',
      // The spoken text of the round and its sound files.
      'GET /api/projects/{project}/morning-round/speech',
      'GET /api/speech/sounds/{id}',
      // What a run would cost; it starts nothing.
      'POST /api/projects/{project}/morning-round/runs/plan',
      // The lanes of the cards a text names; the keys are the body.
      'POST /api/tasks/reference-status',
      'GET /api/projects/{project}/voice-conversation',
      'GET /api/runner/project:{project}/orchestrator-chat/lookups/{id}/events',
      // One open question; the detail takes its query as a body.
      'POST /api/operator/attention/detail',
      'GET /api/auth/iam/operator-approvals',
      'GET /api/decision-records/{id}',
      'GET /api/workspaces/{workspaceId}/team-members/items/{item}',
      // Whether a member can answer here, and the project chat its answer comes from.
      'POST /api/runner/{chat}/orchestrator-chat/recipient',
      'GET /api/runner/{chat}/orchestrator-chat',
      'GET /api/runner/{chat}/orchestrator-chat/team-question',
      'GET /api/runner/{chat}/orchestrator-chat/follow-ups',
      'GET /api/runner/{chat}/orchestrator-chat/turns/{turn}/events',
      // Schedule and skills, for the Owner; it reads the schedule, the runs and the board as well.
      'GET /api/projects/{project}/morning-round/skills',
    ],
    actions: [
      'POST /api/projects/{project}/morning-round/runs',
      'POST /api/tasks/{card}/decision',
      'POST /api/projects/{project}/workbenches/{dossier}/decisions/prepare',
      'POST /api/projects/{project}/workbenches/{dossier}/decisions/confirm',
      'POST /api/auth/iam/operator-approvals/{approval}/approve',
      'POST /api/auth/iam/operator-approvals/{approval}/reject',
      'POST /api/decision-records/{id}/approve-team-hire',
      'POST /api/decision-records/{id}/revert',
      'POST /api/workspaces/{workspaceId}/team-members/items/{item}/decision',
      // The second factor; which address answers depends on the server.
      'POST /api/auth/step-up',
      'POST /api/auth/passkeys/step-up-options',
      'POST /api/v1/studio/auth/step-up',
      'POST /api/v1/studio/auth/passkeys/step-up-options',
      // The conversation of the Owner with a member; none of these changes work.
      'POST /api/projects/{project}/morning-round/voice-session',
      'POST /api/runner/project:{project}/orchestrator-chat/lookups',
      'POST /api/runner/project:{project}/orchestrator-chat/lookups/{id}/stop',
      // A question to a member goes to the project chat, or into its queue while an answer runs.
      'POST /api/runner/{chat}/orchestrator-chat/team-question',
      'POST /api/runner/{chat}/orchestrator-chat/turns',
      'POST /api/runner/{chat}/orchestrator-chat/turns/{turn}/stop',
      'POST /api/runner/{chat}/orchestrator-chat/follow-ups',
      'DELETE /api/runner/{chat}/orchestrator-chat/follow-ups/{question}',
      'POST /api/runner/{chat}/orchestrator-chat/follow-ups/{question}/send-now',
      'PUT /api/projects/{project}/morning-round/settings',
      'PUT /api/projects/{project}/morning-round/board/{role}/choice',
      // A suggestion becomes a card.
      'POST /api/tasks',
    ],
    phone: true,
    load: () => import('./morning-round/morning-round').then(m => m.MorningRoundComponent),
  },
  {
    ...registration('look-and-voice'),
    // A person who speaks.
    icon: [
      'M6 8a3.5 3.5 0 1 0 7 0a3.5 3.5 0 1 0 -7 0',
      'M3 20v-1a5 5 0 0 1 5 -5h3a5 5 0 0 1 5 5v1',
      'M16.5 5.5a4 4 0 0 1 0 5',
      'M19 3a8 8 0 0 1 0 10',
    ],
    reads: [
      ...STUDIO_READS,
      // The teams of the picker; which address answers depends on the server.
      'GET /api/v1/workspaces',
      'GET /api/workspaces',
      // The team file with its members and the roles of the catalogue.
      'POST /api/projects/{project}/team/load',
      'POST /api/workspaces/{workspaceId}/team/load',
      'POST /api/projects/{project}/team/presentation/versions',
      'POST /api/workspaces/{workspaceId}/team/presentation/versions',
      'GET /api/workspaces/{workspaceId}/portraits/{sha256}',
      // The spoken text of today, whether voices can be heard, and the sound files.
      'GET /api/projects/{project}/morning-round/speech',
      'GET /api/workspace/speech',
      'GET /api/workspace/speech/sounds/{id}',
    ],
    actions: [
      // "Try it": the model of the member answers. It stores its token usage only.
      'POST /api/workspaces/{workspaceId}/team-members/{memberId}/presentation/samples',
      // The sample of a voice, after a click on its play button.
      'POST /api/workspace/speech/sample',
      // Both only after "Save": the new pictures, then the team file once.
      'PUT /api/workspaces/{workspaceId}/portraits/{sha256}',
      'POST /api/projects/{project}/team/publish',
      'POST /api/workspaces/{workspaceId}/team/publish',
    ],
    phone: true,
    load: () => import('./look-and-voice/look-and-voice').then(m => m.LookAndVoiceComponent),
  },
];

export function findSubApp(id: string | null | undefined): SubAppManifest | null {
  return SUB_APPS.find(app => app.id === id) ?? null;
}
