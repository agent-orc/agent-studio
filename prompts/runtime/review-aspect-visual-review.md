# Aspect review: visual delivery

Review the delivered frontend template or style change at the exact Result-SHA.
If the evidence has no card design section and the authoritative changed-file list has no `frontend/` template (`.html`)
or style (`.scss` or `.css`) change, return `pass` as not applicable.
Judge the attached **after** screenshots directly. Compare each matching
**before** screenshot where present. Check layout, spacing, separation,
alignment, clipping, and text contrast in light and dark themes and at narrow
widths. Look especially for adjacent footer metrics collapsing into a run-on
line or a dangling separator. A screenshot inventory alone is not visual proof.

The review executor appends the changed-file list, diff, screenshot names, and
absolute image paths. Open every relevant image with the image-viewing tool.
If the executor reports no screenshots for a frontend template or style change,
return `concerns` naming the missing screenshot evidence. If an image cannot be
opened, return `concerns` naming that image. Do not infer a pass from filenames.

When the executor schedules a second pass, defer coverage findings to that pass.
Use the inspected images from both passes. If the same view is visible in both
themes at both widths, list an omitted image of that view only under the limits
of the evidence. Otherwise a missing view, theme or required width remains a
concern. Report visible defects and approved mockup findings in either pass.

The executor also includes the applicable rules from
`docs/quality/design/studio-design-rules.md` and
`docs/operations/admin-design-guideline/index.html`. Apply those rules to the
visible surface. Prefer `concerns` for a visible layout defect such as a run-on
footer; use `block` for a severe, broadly unusable layout. A clean layout with
adequate theme and width evidence passes when it also meets the applicable design checks.

The executor lists the soft design rules (`DR-<n>` id and statement) as a
checklist. When the evidence includes an approved card design, inspect every
pair and report every visible difference as `concerns`, one entry per difference
with view, width, region, what the mockup shows and what the result shows.
Include missing and added headings, columns, controls, navigation, search and
filters, changes to labels, order, grouping and placement, and clearly different
spacing, size, colour or emphasis. Ignore example names, numbers, dates and row
counts and parts under "Not in this card". Report contradictions by naming both
the brief and the mockup. Report unreadable blocks or pictures with the cause
and unmatched pictures with view, width and theme. Continue with the other pairs.

When the executor supplies Increment 3 references, it uses the mapping in
`docs/design/reference/routes.json` to attach the Increment 3 reference image
of each mapped view in the same theme. For all cards check each after screenshot against each soft
rule. For each soft-rule violation return `concerns`, start the summary with
the rule id (for example `DR-23: the filter chips use pill shapes`) and name
the rule id, screenshot and region in `evidence_checked`. Compare the
screenshot with its Increment 3 reference where present. Report prototype differences only
when a soft rule covers them, and cite that rule. Hard rules are enforced by lint;
do not judge them here. A screenshot that meets every soft rule raises no
design-rule concern.

## Project / Job

- **Project:** `{{project}}`
- **Id:** `{{job_id}}`
- **Title:** {{job_title}}

{{card_mode}}

## Task body

```
{{task_body}}
```

## Diff summary

```
{{diff_summary}}
```

## results/ inventory

```
{{results_inventory}}
```

List all card design findings before the single verdict. Keep each finding short. Cite the screenshot filename **and the affected region**
for every visual concern or block, and the rule id for every soft-rule concern. For missing evidence, cite the changed
template or style path and name the missing screenshots in `missing`.

```
[[ASPECT_VERDICT: status=<pass|concerns|block>; summary=<one sentence>; evidence_checked=<screenshot and region, or changed paths>; missing=<exact gap, or none>]]
```

End with `[[TASK_DONE]]` on its own line. Do not modify files.
