# Increment 3 reference images

Rendered views of the [Increment 3 prototype](../prototype-inc3/) at 1440 x 900
CSS pixels in the light and dark theme, one `<view>-<theme>.png` per view. The
visual review attaches the reference of each delivered screenshot's view next
to the screenshot and checks both against the soft rules of the
[Studio design rules](../../quality/design/studio-design-rules.md) (AGT-5041).

## Approved pictures on a card

Attach the approved pictures to the card and put one block in the brief.

```design-reference
{
  "source": "settings-v7",
  "images": [
    { "view": "settings", "width": 1440, "theme": "light", "image": "attachments/settings.png" }
  ]
}
```

Use a nonempty source name, a view matching `^[a-z0-9-]+$`, a positive
integer width in CSS pixels and the theme `light` or `dark`. Each combination
appears once. Use a single PNG, JPEG or WebP filename under `attachments/`
on this card. Supply a matching `results/settings-after-1440-light.png` for
this example. Whole segments select the declared view as in the route mapping
below. Width and theme must both be present and equal. A different width,
another theme or a before picture leaves the approved picture unmatched.

The card supplies the references for this review. Complete pairs take two
of twelve places each, in block order. Other screenshots fill the free places.
The prompt names omitted pairs and screenshots. The reviewer reports each
visible difference, except sample data and items the brief excludes. An
invalid block, an unreadable image or a missing match produces a concern.

A remote reviewer can fetch only a named picture on the card whose live
review claim it holds. The runner validates the image and keeps it beside the
disposable checkout. The repository and published artifacts exclude these files.

## Route mapping for cards without the block

[`routes.json`](routes.json) maps each view to its Studio routes (as listed in
the [shell mapping](../README.md#shell-mapping)), the prototype hash it is
rendered from, and the `match` keys that select it from a screenshot name.

A delivered after screenshot selects the view whose view name or match key
appears rightmost in its path as a whole segment, separated by `/`, `-`, `_` or
`.`. At the same position the longer key wins. Examples:

| Screenshot | View | Reference |
| --- | --- | --- |
| `board/after-1440-light.png` | taskboard | `taskboard-light.png` |
| `projects-wiki-after-1440-dark.png` | wiki | `wiki-dark.png` |
| `decision-desk-after-390-light.png` | decisions | `decisions-light.png` |
| `footer/after-1920-light.png` | none | none |

The theme comes from the screenshot name and defaults to light. Before
screenshots get no reference. Without a card block, both review paths attach delivered pictures first and use
the remaining slots under the twelve-image limit for references. The
[visual review selection rule](../../system/domains/review.md#screenshot-backed-visual-review)
defines which views receive a slot.

## Regenerate

From `frontend/`, after a prototype or mapping change:

```sh
npm run design:references            # every view
npm run design:references -- wiki    # one or more views by name
```

The script (`frontend/scripts/render-design-references.mjs`) opens
`docs/design/prototype-inc3/index.html` from disk with Playwright Chromium,
turns prototype notes off, sets the theme with the prototype's theme switch,
and overwrites the images. Commit the changed images with the change that
caused them.
