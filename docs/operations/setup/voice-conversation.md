# Voice conversation in the morning round

The Owner can talk with a team member on the member's page of the morning round
(AGT-5520). A fast model of Google leads the conversation. It answers from the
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
4. Open `#/apps/morning-round`, choose a person and press **Talk with …**. The browser
   asks for the microphone once.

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

## What goes to Google

| Data | Way |
|---|---|
| Speech of the Owner, typed messages | Browser to Google, during the conversation |
| Text of the member: live figure with its entries, the written report of the round with its prepared questions or else the latest report, project name, name and role of the member | Studio server to Google, as part of the instructions |
| Spoken form of a looked-up answer, one or two sentences | Browser to Google |
| Notes the model wrote | They come from Google; Studio sends nothing back but "written" |

The full text and the sources of a looked-up answer, the board, the repository and
the key do not go to Google through the browser. The lookup itself uses the
member's chat model with its own provider; see
[Lookups](../../concepts/orchestrator-chat.md#lookups-agt-5519).

In the free tier Google may use this data to improve its products. In the paid tier
it does not, according to the [pricing page](https://ai.google.dev/gemini-api/docs/pricing).
Studio cannot see which tier a key belongs to.

The instructions of the fast model are the prompt template `morning-round-voice.md`,
which the prompt settings (`#/workspace/settings/prompts`) show and can change like every
other template.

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
| `POST /api/projects/{projectName}/morning-round/voice-session` with `{ instanceId, pageText }` | Owner, signed in as a person | `{ token, expiresAt, setup, lookupModel }`, not cached |

`PUT` checks the person, then `enabled`, then the project. `POST` checks the person, the
project, the two fields, the setting, the project's state, the member and the key in this
order, and asks Google only when all of them hold. Spaces around `instanceId` and
`pageText` do not count. `POST` takes no other field: a body with an unknown field gets
`400` without an `errorCode`, as does a body that is not valid JSON on either route.

Any other refusal is `{ errorCode, error }`:

| `errorCode` | Status | Meaning |
|---|---|---|
| `owner-required` | 403 | another person, an API token or a service account |
| `not-found` | 404 | unknown project |
| `enabled-required` | 400 | `PUT` without a value for `enabled` |
| `voice-invalid` | 400 | an `instanceId` that is missing, empty or longer than 200 characters, or a `pageText` that is missing, empty or longer than 12,000 characters |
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
| "The microphone is not allowed." | The browser or a proxy's `Permissions-Policy` refuses it |
| "The microphone needs an HTTPS address." | The page was opened over plain HTTP |
