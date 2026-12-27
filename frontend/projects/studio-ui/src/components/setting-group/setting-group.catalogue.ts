import { SettingGroupComponent } from './setting-group.component';
import type { CatalogueEntry } from '../../catalogue';

export const entry: CatalogueEntry = {
  ...{
  "id": "setting-group",
  "states": [
    {
      "id": "default",
      "inputs": {
        "heading": "Usage limits"
      }
    },
    {
      "id": "description",
      "inputs": {
        "heading": "Usage limits",
        "description": "Automatic pickup stops when the usage of a CLI crosses its cap."
      }
    }
  ],
  "documentation": "# setting-group\n\nUse `import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component'` and `<sui-setting-group>`.\n\nPurpose: one group of a settings page: a heading and one card below it that holds `<sui-setting-row>` elements with a thin line between them. An element marked `settingGroupAside` sits at the end of the heading line.\n\nInputs: heading, description. The controller contains the input types and defaults.\n\nStates: default, description. See the adjacent `setting-group.catalogue.ts` for reproducible inputs.\n\nKeyboard: the group adds no Tab stop. Its section takes its name from the heading.\n\nDo: put `<sui-setting-row>` elements directly into the group, also inside `@if` and `@for`. Stack several groups in an element with the class `setting-stack`.\nDo not: put a card or a second group into the card, or give a row its own background.\n\n## Example\n\n```html\n<sui-setting-group heading=\"Usage limits\">\n  <sui-setting-row label=\"Threshold\" hint=\"Longest wait in minutes.\" controlId=\"threshold\">\n    <input id=\"threshold\" type=\"number\" />\n  </sui-setting-row>\n</sui-setting-group>\n```\n",
  "overlay": false
},
  component: SettingGroupComponent,
};
