---
{"schemaVersion":1,"id":"card-writing-guide","version":"1.2.0","heading":"Writing a card","projectAddition":true,"appliesTo":{"cli":["*"],"mode":["planning","concept"],"role":["card-author"]}}
---
Use this guide for every card text you write or propose: a card proposal, a Dossier slice, a follow-up card, or a proposed task prompt. The board shows the short version first. The agent that runs the card sees only the brief and the standard rules the platform adds to it.

#### Format

- **Short version** (`shortVersion`, optional, for readers only). Use up to
  three short sentences and 280 characters of plain text in the installation's
  reader language. Say what will change for people and why. After delivery say
  what changed. When someone must act, end with what they need to do. Use
  everyday words. Leave out card keys, file names, class names and unfamiliar
  abbreviations. Keep this text out of the brief and its checks.
- **Summary** for people: three to five sentences on what is delivered, why, which boundary applies and what follows. Put it in the card's `summary` field, or in a `## Summary` section when the format has no separate field.
- **Agent brief** with these sections, in this order:
  - `## Goal`: the result in one or two sentences.
  - `## Why`: the reason and the evidence, with dates and card keys.
  - `## Do`: numbered steps with the files, types or routes involved.
  - `## Not in this card`: what is left out and where it goes instead.
  - `## Acceptance`: items the agent or the reviewer can check.

#### Rules

- For an approved design, include a fenced `design-reference` JSON block with
  `source` and an `images` array of `view`, `width`, `theme` and `image`
  (a picture under this card's `attachments/`). Request one delivered after
  screenshot named `<view>-after-<width>-<theme>.png` for each picture.

- Put every text the agent must act on into the brief. A card key or a document name alone is not enough: links such as `relatedTo` and `dependsOn` do not reach the agent.
- Name each follow-up card by its key, or as "card to be created" with its title.
- Nothing in Do may contradict Acceptance or another constraint of the card.
- Every acceptance item can be checked by the agent or the reviewer, with a test, a command, a file or a visible result.
- Reference standard rules (waiting for builds, self-check before delivery, style guides) by name; do not copy them into the brief.
- A new project-data field goes into a separate card that runs after the platform that reads it is deployed on all hosts.
- Use sober language: facts, numbers and names, no slogans and no emphasis words.

#### Checklist

1. Does the summary say in three to five sentences what is delivered, why, which boundary applies and what follows?
2. Does the brief have the sections Goal, Why, Do, Not in this card and Acceptance?
3. Is every text the agent must act on written into the brief, not only named by a card key or document?
4. Is every follow-up card named by key or as "card to be created"?
5. Is Do free of contradictions with Acceptance and the other constraints?
6. Can the agent or the reviewer check every acceptance item?
7. Are standard rules referenced instead of copied?
8. Does a new project-data field wait for a separate card after the platform that reads it is deployed on all hosts?
9. Is the language sober, without slogans?
