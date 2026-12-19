---
name: design-playful
description: Playful design direction for a Design lead - bold colour, purposeful motion, illustration and a recurring character, while staying accessible and fast. Includes hard rules, a build-and-look process with a mandatory second look at own screenshots, anti-patterns, and a check page that shows the direction on a quiz screen.
sentinel: TASKBOARD-SKILL-DESIGN-PLAYFUL
---

# Design: playful

> Pickup probe sentinel `TASKBOARD-SKILL-DESIGN-PLAYFUL`. Echo it when the orchestrator asks whether this skill loaded.

The product feels like a game a learner wants to come back to. Bold colour,
a friendly character, round shapes and motion that rewards progress make hard
content approachable. Playful never means careless: every screen still meets
AA contrast, keeps focus visible, respects reduced motion and loads fast. The
check page [references/check.html](references/check.html) shows the direction
on one quiz screen; open it before you start and match its feel.

Use this skill for a product you design from scratch or redesign as a whole.
In an existing product with its own style guide, that style guide wins. For
the Studio itself, use `studio-design` instead.

## Hard rules

1. **A named palette of four to six bold colours.** Give each colour a role
   (primary action, progress, success, hint, character, surface) and keep the
   role on every screen. Saturated fills are welcome; text on a fill uses the
   ink or white that reaches 4.5:1 on it, checked for each pair.
2. **A recurring character.** One simple inline SVG character (a few shapes,
   two or three expressions) that reacts to the learner: idle, thinking,
   cheering. It sits beside the content, never on top of text or controls.
3. **Round, chunky shapes.** Large radii, thick borders or solid offset
   shadows, big touch targets (at least 48 px). Pick one shape language and
   use it for buttons, cards and inputs alike.
4. **Motion rewards and explains.** Animate progress, a submitted answer, a
   correct result and the character's reaction, each under 400 ms with a
   spring or overshoot ease. Under `prefers-reduced-motion: reduce` every
   animation and transition drops to none and the state change stays visible.
5. **Accessible.** WCAG AA contrast for text (4.5:1), large text, UI parts and
   the focus ring (3:1) in light and dark. Focus is a thick visible ring that
   contrasts with every fill it can sit on. Colour never carries meaning
   alone; pair it with text or an icon. Illustrations get `alt` text or
   `aria-hidden="true"` when they are decorative.
6. **Fast.** Illustrations are inline SVG or small optimised files; no video
   or Lottie on the first screen; motion uses `transform` and `opacity` only.
   A screen reaches Largest Contentful Paint under 2.5 s on a mid phone.
7. **Readable content.** Text in the reading area stays calm: body at least
   17 px, line height 1.5, measure under 70 characters, one display face for
   headings and one readable face for text, self-hosted `woff2`.
8. **Light and dark from one token set.** Follow `prefers-color-scheme`; dark
   keeps the same palette roles on a deep coloured ground, not pure black.

## Process

1. **Direction.** Write five lines before any code: palette with roles and
   contrast pairs, the character and its expressions, the shape language,
   the three moments that get motion, and the type pair.
2. **Tokens.** Put colours, radii, shadows, spacing, durations and both
   themes in one block of CSS custom properties.
3. **Build** the screens with real copy. Draw the character once and reuse it.
4. **First look.** Screenshot every changed screen at 1400 and 390 px in
   light and dark, and record the key motion once (a short clip or a frame
   strip). Look at each one yourself and write down what you see: is the
   question still the first thing the eye reads, does any fill fail contrast,
   does the character crowd the content at 390 px.
5. **Second look (mandatory).** Fix what you found, screenshot again and
   compare side by side with the first round. Repeat the screenshots with
   reduced motion emulated and confirm nothing is hidden or stuck. Deliver
   only when the second round is both livelier and clearer; else do a third.
6. **Check.** Run an automated contrast and accessibility check (axe or
   Lighthouse), tab through each screen once, and note the Lighthouse
   performance score of the heaviest screen.
7. **Deliver** the direction lines, the final screenshots and one sentence
   per screen on what changed between the first and the second look.

## Anti-patterns

- Rainbow without roles: a colour that means one thing here and another there.
- White text on yellow, lime or light cyan; any fill pair below AA.
- Confetti, shaking or bouncing that runs on its own or repeats; motion that
  delays input; animation that ignores reduced motion.
- A character that covers the question, the answer field or the button.
- Emoji or clip-art in place of a drawn character; stock illustration packs
  mixed in different styles.
- Gradients, glassmorphism and neon glow as a substitute for real colour.
- Heavy assets: autoplay video, unoptimised PNG illustrations, icon fonts.
- Childish copy; playful tone is in the visuals, the content stays precise.
