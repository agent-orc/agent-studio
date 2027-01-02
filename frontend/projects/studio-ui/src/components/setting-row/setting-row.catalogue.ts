import { SettingRowComponent } from './setting-row.component';
import type { CatalogueEntry } from '../../catalogue';

export const entry: CatalogueEntry = {
  ...{
  "id": "setting-row",
  "states": [
    {
      "id": "default",
      "inputs": {
        "label": "Integration branch",
        "hint": "Leave empty to follow origin/HEAD."
      }
    },
    {
      "id": "inherited",
      "inputs": {
        "label": "Default agent",
        "hint": "Used when a task names no agent.",
        "source": "Workspace default"
      }
    },
    {
      "id": "block",
      "inputs": {
        "label": "Setup",
        "hint": "The content stands below the label at every width.",
        "block": true
      }
    }
  ],
  "documentation": "# setting-row\n\nUse `import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component'` and `<sui-setting-row>`.\n\nPurpose: one setting in the card of a `<sui-setting-group>`. The label and one muted sentence stand left, the projected control right at 320 px for text and select fields. Below 768 px the control follows the sentence over the full width.\n\nInputs: label, hint, controlId, source, block. The controller contains the input types and defaults.\n\nStates: default, inherited, block. See the adjacent `setting-row.catalogue.ts` for reproducible inputs.\n\nKeyboard: the row adds no Tab stop; the projected control keeps its own keyboard behavior.\n\nDo: set `controlId` to the id of the control, so that the label names it. Mark text that needs markup or a live region with `settingHint`. Wrap two fields of one setting in `setting-row__fields` and buttons in `setting-row__actions`. Use `setting-row__error` for a refused value and `setting-row__success` for a saved one.\nDo not: set the width or the frame of a projected field on a page.\n\n## Example\n\n```html\n<sui-setting-row label=\"Integration branch\" hint=\"Leave empty to follow origin/HEAD.\" controlId=\"branch\">\n  <input id=\"branch\" type=\"text\" />\n</sui-setting-row>\n```\n",
  "overlay": false
},
  component: SettingRowComponent,
};
