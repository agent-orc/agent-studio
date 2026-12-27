# setting-row

Use `import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component'` and `<sui-setting-row>`.

Purpose: one setting in the card of a `<sui-setting-group>`. The label and one muted sentence stand left, the projected control right at 320 px for text and select fields. Below 768 px the control follows the sentence over the full width.

Inputs: label, hint, controlId, source, block. The controller contains the input types and defaults.

States: default, inherited, block. See the adjacent `setting-row.catalogue.ts` for reproducible inputs.

Keyboard: the row adds no Tab stop; the projected control keeps its own keyboard behavior.

Do: set `controlId` to the id of the control, so that the label names it. Mark text that needs markup or a live region with `settingHint`. Wrap two fields of one setting in `setting-row__fields` and buttons in `setting-row__actions`. Use `setting-row__error` for a refused value and `setting-row__success` for a saved one.
Do not: set the width or the frame of a projected field on a page.

## Example

```html
<sui-setting-row label="Integration branch" hint="Leave empty to follow origin/HEAD." controlId="branch">
  <input id="branch" type="text" />
</sui-setting-row>
```
