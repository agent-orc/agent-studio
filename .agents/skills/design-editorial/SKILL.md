---
name: design-editorial
description: Editorial design direction for a Design lead - typography-led, calm and reading first. Generous white space, one accent colour, a strict type scale, long-form layouts, illustrations only where they explain. Includes hard rules, a build-and-look process with a mandatory second look at own screenshots, anti-patterns, and a check page that shows the direction on a quiz screen.
sentinel: TASKBOARD-SKILL-DESIGN-EDITORIAL
---

# Design: editorial

> Pickup probe sentinel `TASKBOARD-SKILL-DESIGN-EDITORIAL`. Echo it when the orchestrator asks whether this skill loaded.

The product reads like a well-set book or a good long-form article. Type does
the work that colour, boxes and decoration do elsewhere. A learner should feel
that the page is quiet and that the next sentence is the most important thing
on it. The check page [references/check.html](references/check.html) shows the
direction on one quiz screen; open it before you start and match its feel.

Use this skill for a product you design from scratch or redesign as a whole.
In an existing product with its own style guide, that style guide wins. For
the Studio itself, use `studio-design` instead.

## Hard rules

1. **Strict type scale.** One modular scale (ratio 1.25 or 1.333) with at most
   six steps, defined once as tokens. Every font size on screen is one of them.
   Body text is at least 18 px on desktop and 17 px on a phone, line height
   1.5 to 1.65, measure 60 to 72 characters (`max-width: 66ch`).
2. **Two families at most, clearly different.** A text face for reading
   (serif or humanist sans) and one contrasting face for headings, labels and
   numbers. Self-host the `woff2` files with `font-display: swap`; no font CDN.
3. **One accent colour.** Ink, paper and greys carry the page. One accent
   marks the primary action, links, focus and progress, nothing else. Status
   colours (error, success) appear only next to the thing they describe.
4. **White space is structure.** Separate sections with space and type, not
   with boxes, cards, shadows or background tints. A thin rule is allowed
   where two blocks of equal weight meet.
5. **Long-form layout.** A single reading column; side notes, figures and
   asides sit in a margin column on wide screens and flow inline on phones.
   Nothing competes with the column for attention.
6. **Illustrations only where they explain.** A diagram, chart or figure must
   carry information the text cannot carry as well; each has a caption. No
   decorative hero images, stock photos, blobs or patterns.
7. **Accessible.** Text and controls meet WCAG AA contrast (4.5:1 text, 3:1
   large text, UI parts and the focus ring) in light and dark. Focus is always
   visible (2 px accent outline with offset). Motion is limited to short fades
   and progress changes and drops to none under
   `prefers-reduced-motion: reduce`. Touch targets are at least 44 px.
8. **Light and dark from one token set.** Follow `prefers-color-scheme`; dark
   is a deep neutral ink, not pure black, with the same accent lightened until
   it passes AA.

## Process

1. **Direction.** Write five lines before any code: reading face, heading
   face, scale ratio, accent colour with its contrast on paper and on ink, and
   the column widths at 1400 and 390 px.
2. **Tokens.** Put the scale, spacing (multiples of one base unit), colours
   and both themes in one block of CSS custom properties.
3. **Build** the screens with real copy at real length. Never lay out
   placeholder text; editorial design lives on real sentences.
4. **First look.** Screenshot every changed screen at 1400 and 390 px in
   light and dark. Look at each one yourself and write down what you see:
   measure, rhythm between headings and paragraphs, where the eye lands first,
   anything that is not on the scale.
5. **Second look (mandatory).** Fix what you found, screenshot again and
   compare side by side with the first round. Read one screen top to bottom
   at phone width as a learner would. Deliver only when the second round is
   calmer and clearer than the first; if it is not, do a third.
6. **Check.** Run an automated contrast and accessibility check (axe or
   Lighthouse) and tab through each screen once to see the focus order.
7. **Deliver** the direction lines, the final screenshots and one sentence
   per screen on what changed between the first and the second look.

## Anti-patterns

- Cards inside cards, drop shadows, gradients, glass, glow.
- A second or third accent colour "for variety"; coloured section bands.
- Font sizes off the scale, centred long paragraphs, justified text with
  rivers, line length over 80 characters.
- The default model look: cream or paper-yellow ground with a terracotta
  accent and a serif display headline. Use a neutral or cool paper instead.
- All-caps body text, letter-spaced paragraphs, light grey text below AA.
- Decorative illustration, emoji as icons, icon rows that repeat the heading.
- Motion that draws attention away from reading: parallax, scroll-jacking,
  autoplay, idle pulsing.
