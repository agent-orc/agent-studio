# Voice conversation

The Owner can talk with a team member on the member's page of the morning round
(AGT-5520) and in the phone view, on Today, on a question and on Team (AGT-5595). Both use the
same key, setting, route and limits. A fast model of Google leads the conversation. It answers from the
text of the page; every other question goes to the member's own chat model in
Studio, and the page shows that answer with its mark and sources.

The conversation is off until the Owner sets it up. It decides nothing: a spoken
yes starts nothing, and no card is created.

## Set it up

1. Create an API key for the Gemini API in [Google AI Studio](https://aistudio.google.com/api-keys),
   in a Google project that only Studio uses. Decide there whether the
   project is on the free or the paid tier; see [What goes to Google](#what-goes-to-google).
2. Open **Workspace settings > Security and T2 > Google Gemini**
   (`#/workspace/settings/gemini`), save the key and test it there. "Read the morning
   round aloud" uses the same key; when it is stored already, steps 1 and 2 are done.
3. Open the project's **Settings > Agents and models**, switch on **Voice conversation
   in the morning round** and save. Only the Owner can do this, and each change is in
   the control-plane audit as `project.voice-conversation.set`.
4. Open `#/apps/morning-round`, choose a person and press **Talk with …**, or tap
   **Talk to …** in the phone view. The browser asks for the microphone once.

The microphone needs HTTPS or `localhost`. The delivered Caddy configurations allow it
for the Studio pages. An own proxy in front of Studio must not replace these two
headers of the shell:

| Header | Needed value |
|---|---|
| `Permissions-Policy` | contains `microphone=(self)` |
| `Content-Security-Policy` | `connect-src` contains `wss://generativelanguage.googleapis.com` |

An installation that keeps a copy of the Caddyfiles, for example a k3s overlay, takes
the new values over with its next deploy.

## Talk

| Element | Behaviour |
|---|---|
| Talk | Connects after the microphone was allowed. A report that is read aloud stops; "Listen" or "Play" during a conversation ends the conversation. While the setting is off, or for a person who is not the Owner, the button is absent and the page connects to nothing outside Studio |
| Mute, End | Mute sends silence until Unmute. End closes microphone and connection; transcript, notes and answers stay until another page opens |
| Typed message | Goes to the same conversation as speech |
| Checking | A question to the member's chat model: model, seconds, current step and Stop. Then the text, the mark (Proven, Derived, Not found out) and the sources. This box counts; the voice only sums it up |
| Notes | Lines the member wrote down on request. Copy puts them into the clipboard; Studio does not store them |
| Limits | The conversation ends after 90 seconds of silence and after ten minutes. A running lookup is no silence |

### On the phone

| Place | Button | Whom and about what |
|---|---|---|
| Today | Talk to <name> | The chief of staff, about what Today shows |
| A question | Talk to <name> about it | The member who recommends an answer, about this question. Without such a member the button is absent |
| Team | Talk to the team | The chief of staff, about the whole team |
| Team, each member, and the page of a member | Talk | This member, about its own work |

One tap starts the conversation on a page of its own, `#/m/talk`, with the state (Listening,
Thinking, Speaking, Looking something up), the words of both sides, Mute and End. A member
who cannot answer has no button. Without a key, with the setting off, or for a person who
is not the Owner, the same buttons say "Write to <name>" and open the chat. The setting counts
for the project the member answers in; on a question it is the project of the question.

- **Proposed answers.** On Today and on a question the member can propose an answer. The page shows it as a
  proposal with a link. Only a tap on the question itself answers it.
- **Pause.** When the page is hidden, the browser sends no more speech from that moment on, and the
  member stops speaking. A person who comes back within five seconds sees "Paused". The microphone
  and the voice go on only after a tap on Continue.
- **End.** Leaving the page ends the conversation. It also ends when the page is hidden
  for five seconds, as with a locked screen or another app, and when a call takes the
  microphone. The page then says why. Nothing is recorded, and the words are gone when the page closes.

### The screen stays on

While a conversation runs, in the morning round too, the page asks the browser to keep the
screen on (Screen Wake Lock API). When the browser has no such function, refuses it or
takes it back, the conversation goes on and the page says "Your screen may turn off. Touch it now and then."

- An app installed on the home screen of an iPhone needs iOS 18.4 or newer for this.
- Firefox on Android refuses it at 5 percent battery or less without a charger.
- A battery saver can turn the screen off although the browser agreed. No page can see that;
  the conversation then ends like with every locked screen.

## What goes to Google

| Data | Way |
|---|---|
| Speech of the Owner, typed messages | Browser to Google, during the conversation |
| Text of the member: live figure with its entries, the written report of the round with its prepared questions or else the latest report, project name, name and role of the member | Studio server to Google, as part of the instructions |
| On the phone instead: title and short text of the page the conversation started on, such as the open question with its choices, or the members with their last results | Studio server to Google, as part of the instructions |
| Spoken form of a looked-up answer, one or two sentences | Browser to Google |
| Notes the model wrote | They come from Google; Studio sends nothing back but "written" |

The full text and the sources of a looked-up answer, the board, the repository and
the key do not go to Google through the browser. The lookup itself uses the
member's chat model with its own provider; see
[Lookups](../../concepts/orchestrator-chat.md#lookups-agt-5519).

In the free tier Google may use this data to improve its products. In the paid tier
it does not, according to the [pricing page](https://ai.google.dev/gemini-api/docs/pricing).
Studio cannot see which tier a key belongs to.

The instructions of the fast model are the prompt templates `morning-round-voice.md` and
`phone-voice.md`, which the prompt settings (`#/workspace/settings/prompts`) show and can
change like every other template. The server chooses the template by the place the
conversation starts on.

## Cost

List price of `gemini-live-1` on 27 December 2026: 3 US dollars per million tokens of
audio in and 12 US dollars per million tokens of audio out. Calculated, this is about
5 US cents per minute of conversation; ten minutes, the longest one, cost about 50 US
cents. This is a calculation, not a measurement. Google bills it to the project of the
key; Studio does not count these tokens. A lookup costs tokens of the member's chat
model and counts in the project chat's usage.

## How the key is protected

- The key stays in the secret store. The server reads it for each conversation with
  `GetForPlatformAsync` (audited, purpose `voice-conversation`) and sends it only to
  `generativelanguage.googleapis.com` in a request header. No workload, such as a run, a gate or a
  deploy, ever receives it.
- The browser gets a token that opens one session within one minute and is valid for
  15 minutes. It is bound to the complete setup: model, instructions and tools. Google
  ignores a setup the browser changes.
- An error of Google appears with its HTTP status only. Its text is neither shown nor
  logged, because it can repeat the key.
- The public demo refuses the route and keeps its microphone closed.

## Routes

| Route | Who | Result |
|---|---|---|
| `GET /api/projects/{projectName}/voice-conversation` | `project.read` | `{ enabled, keyStored, canEdit }`; a project without a value has `enabled: false`, and a secret store that cannot be read gives `keyStored: false` |
| `PUT /api/projects/{projectName}/voice-conversation` with `{ enabled }` | Owner, signed in as a person | the new state |
| `POST /api/projects/{projectName}/morning-round/voice-session` with `{ instanceId, pageText, place?, pageTitle? }` | Owner, signed in as a person | `{ token, expiresAt, setup, lookupModel }`, not cached |

`place` is `morning-round` (the default), `today`, `question`, `team` or `member`. It chooses the
instructions, and whether the model gets the call `propose_answer`: only for `today` and
`question`. `pageTitle` takes at most 300 characters; the morning round does not use it.

`PUT` checks the person, then `enabled`, then the project. `POST` checks the person, the
project, the fields, the setting, the project's state, the member and the key in this
order, and asks Google only when all of them hold. Spaces around `instanceId`,
`pageText` and `pageTitle` do not count. `POST` takes no other field: a body with an unknown field gets
`400` without an `errorCode`, as does a body that is not valid JSON on either route.

Any other refusal is `{ errorCode, error }`:

| `errorCode` | Status | Meaning |
|---|---|---|
| `owner-required` | 403 | another person, an API token or a service account |
| `not-found` | 404 | unknown project |
| `enabled-required` | 400 | `PUT` without a value for `enabled` |
| `voice-invalid` | 400 | an `instanceId` that is missing, empty or longer than 200 characters, a `pageText` that is missing, empty or longer than 12,000 characters, an unknown `place`, or a `pageTitle` that is longer than 300 characters |
| `voice-off` | 409 | the setting is off |
| `voice-member-<reason>` | 409 | the member cannot answer: `paused`, `retired`, `out-of-scope` (does not cover this project) or `inactive` (not active or unknown) |
| `voice-project-unavailable` | 409 | the project is archived or not registered |
| `voice-key-missing` | 409 | no key is stored, or it was revoked |
| `voice-key-unreadable` | 503 | the secret store cannot be read |
| `voice-provider-failed` | 502 | Google refused, did not answer in ten seconds or sent no token |

## Problems

| What you see | Reason |
|---|---|
| "The voice conversation needs a Google key" | Step 2 is missing, or the key was revoked. The link below the message opens the card Google Gemini |
| "Google refused the conversation (HTTP 400)" or 403 | The key is wrong, restricted or its project has no access to the Live API |
| "Google refused the conversation (HTTP 429)" | The quota of the key's project is used up |
| "The connection to Google failed." | The browser cannot reach `wss://generativelanguage.googleapis.com`, or a proxy replaced the `Content-Security-Policy` |
| "Write to" instead of "Talk to" on the phone | No key, the setting of the project is off, or the person is not the Owner. The phone reads this again after one minute |
| "Your screen may turn off." | The browser gives no wake lock; see [The screen stays on](#the-screen-stays-on) |
| "The microphone is not allowed." | The browser or a proxy's `Permissions-Policy` refuses it |
| "The microphone needs an HTTPS address." | The page was opened over plain HTTP |
