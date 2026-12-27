# setting-group

Use `import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component'` and `<sui-setting-group>`.

Purpose: one group of a settings page: a heading and one card below it that holds `<sui-setting-row>` elements with a thin line between them. An element marked `settingGroupAside` sits at the end of the heading line.

Inputs: heading, description. The controller contains the input types and defaults.

States: default, description. See the adjacent `setting-group.catalogue.ts` for reproducible inputs.

Keyboard: the group adds no Tab stop. Its section takes its name from the heading.

Do: put `<sui-setting-row>` elements directly into the group, also inside `@if` and `@for`. Stack several groups in an element with the class `setting-stack`.
Do not: put a card or a second group into the card, or give a row its own background.

## Example

```html
<sui-setting-group heading="Usage limits">
  <sui-setting-row label="Threshold" hint="Longest wait in minutes." controlId="threshold">
    <input id="threshold" type="number" />
  </sui-setting-row>
</sui-setting-group>
```
