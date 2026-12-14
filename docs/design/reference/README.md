# Increment 3 reference images

Rendered views of the [Increment 3 prototype](../prototype-inc3/) at 1440 x 900
CSS pixels in the light and dark theme, one `<view>-<theme>.png` per view. The
visual review attaches the reference of each delivered screenshot's view next
to the screenshot and checks both against the soft rules of the
[Studio design rules](../../quality/design/studio-design-rules.md) (AGT-5041).

## Route mapping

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
screenshots get no reference. References share the existing image limits: the
local review attaches at most eight images (after screenshots, then references,
then before screenshots); the remote review lists references only while the
copied screenshots leave room under its twelve-image limit.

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
