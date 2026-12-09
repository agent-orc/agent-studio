import { ProductStateBadgeComponent } from './product-state-badge.component';
import type { CatalogueEntry } from '../../catalogue';

export const entry: CatalogueEntry = {
  ...{
  "id": "product-state-badge",
  "states": [
    {
      "id": "live",
      "inputs": {
        "value": {
          "state": "live",
          "release": {
            "id": "rel-3",
            "version": "2026.12.07.3",
            "commitSha": "0acd12a517",
            "createdAtUtc": "2026-12-07T13:40:00Z",
            "productVersion": "0.9.5",
            "productTag": "v0.9.5",
            "commitsAfterTag": 214
          },
          "changedAfterRelease": false,
          "environments": [
            {
              "environmentId": "studio-instance",
              "name": "Production",
              "kind": "production",
              "state": "live",
              "release": {
                "id": "rel-3",
                "version": "2026.12.07.3",
                "commitSha": "0acd12a517",
                "createdAtUtc": "2026-12-07T13:40:00Z",
                "productVersion": "0.9.5",
                "productTag": "v0.9.5",
                "commitsAfterTag": 214
              },
              "sinceUtc": "2026-12-07T14:02:00Z",
              "planned": false
            }
          ],
          "plannedNotDeployed": []
        }
      }
    },
    {
      "id": "released",
      "inputs": {
        "value": {
          "state": "released",
          "release": {
            "id": "rel-3",
            "version": "2026.12.07.3",
            "commitSha": "0acd12a517",
            "createdAtUtc": "2026-12-07T13:40:00Z",
            "productVersion": "0.9.5",
            "productTag": "v0.9.5",
            "commitsAfterTag": 214
          },
          "changedAfterRelease": false,
          "environments": [
            {
              "environmentId": "studio-instance",
              "name": "Production",
              "kind": "production",
              "state": "not-deployed",
              "release": null,
              "sinceUtc": null,
              "planned": false
            }
          ],
          "plannedNotDeployed": []
        }
      }
    },
    {
      "id": "on-develop",
      "inputs": {
        "value": {
          "state": "on-develop",
          "release": null,
          "changedAfterRelease": false,
          "environments": [
            {
              "environmentId": "studio-instance",
              "name": "Production",
              "kind": "production",
              "state": "not-deployed",
              "release": null,
              "sinceUtc": null,
              "planned": true
            }
          ],
          "plannedNotDeployed": [
            "Production"
          ]
        }
      }
    },
    {
      "id": "changed-after-release",
      "inputs": {
        "value": {
          "state": "on-develop",
          "release": {
            "id": "rel-2",
            "version": "2026.12.05.1",
            "commitSha": "6759fe3032",
            "createdAtUtc": "2026-12-05T09:10:00Z",
            "productVersion": "0.9.5",
            "productTag": "v0.9.5",
            "commitsAfterTag": 160
          },
          "changedAfterRelease": true,
          "environments": [
            {
              "environmentId": "studio-instance",
              "name": "Production",
              "kind": "production",
              "state": "older",
              "release": {
                "id": "rel-2",
                "version": "2026.12.05.1",
                "commitSha": "6759fe3032",
                "createdAtUtc": "2026-12-05T09:10:00Z",
                "productVersion": "0.9.5",
                "productTag": "v0.9.5",
                "commitsAfterTag": 160
              },
              "sinceUtc": "2026-12-05T10:00:00Z",
              "planned": false
            }
          ],
          "plannedNotDeployed": [],
          "lastChange": {
            "sha": "11de15e8b8d0",
            "atUtc": "2026-12-08T08:30:00Z"
          }
        }
      }
    },
    {
      "id": "planned",
      "inputs": {
        "value": {
          "state": "planned",
          "release": null,
          "changedAfterRelease": false,
          "environments": [
            {
              "environmentId": "studio-instance",
              "name": "Production",
              "kind": "production",
              "state": "not-deployed",
              "release": null,
              "sinceUtc": null,
              "planned": false
            }
          ],
          "plannedNotDeployed": []
        }
      }
    },
    {
      "id": "document-mixed",
      "inputs": {
        "value": {
          "state": "on-develop",
          "release": null,
          "changedAfterRelease": false,
          "environments": [
            {
              "environmentId": "studio-instance",
              "name": "Production",
              "kind": "production",
              "state": "partial",
              "release": {
                "id": "rel-3",
                "version": "2026.12.07.3",
                "commitSha": "0acd12a517",
                "createdAtUtc": "2026-12-07T13:40:00Z",
                "productVersion": "0.9.5",
                "productTag": "v0.9.5",
                "commitsAfterTag": 214
              },
              "sinceUtc": "2026-12-07T14:02:00Z",
              "planned": false,
              "liveCount": 3,
              "total": 5
            }
          ],
          "plannedNotDeployed": [],
          "counts": {
            "planned": 1,
            "onDevelop": 1,
            "released": 0,
            "live": 3,
            "noDelivery": 1,
            "unknown": 0
          }
        }
      }
    },
    {
      "id": "compact",
      "inputs": {
        "value": {
          "state": "live",
          "release": {
            "id": "rel-3",
            "version": "2026.12.07.3",
            "commitSha": "0acd12a517",
            "createdAtUtc": "2026-12-07T13:40:00Z",
            "productVersion": "0.9.5",
            "productTag": "v0.9.5",
            "commitsAfterTag": 214
          },
          "changedAfterRelease": false,
          "environments": [
            {
              "environmentId": "studio-instance",
              "name": "Production",
              "kind": "production",
              "state": "live",
              "release": {
                "id": "rel-3",
                "version": "2026.12.07.3",
                "commitSha": "0acd12a517",
                "createdAtUtc": "2026-12-07T13:40:00Z",
                "productVersion": "0.9.5",
                "productTag": "v0.9.5",
                "commitsAfterTag": 214
              },
              "sinceUtc": "2026-12-07T14:02:00Z",
              "planned": false
            }
          ],
          "plannedNotDeployed": []
        },
        "compact": true
      }
    }
  ],
  "documentation": "# product-state-badge\n\nUse `import { ProductStateBadgeComponent } from '@studio/ui'` and `<sui-product-state-badge>`.\n\nPurpose: the one product-state badge (AGT-4785). It shows how far an object has reached in delivery, derived from `GET /api/product-state` and never set by hand: \"Live on Production · 0.9.5\", \"Released · 0.9.5\", \"On develop\", \"Planned\", \"Changed on develop, not released\" or \"No delivery\". Documents add \"n of m live\" while their cards are mixed.\n\nInputs: value (one entry of the product-state response), compact, testId. `product-state.ts` exports the types and the label, tone and tooltip functions.\n\nStates: live, released, on-develop, changed-after-release, planned, document-mixed, compact. See the adjacent `product-state-badge.catalogue.ts` for reproducible inputs.\n\nTooltip: the label, then one line per environment (live since, release version and the product version it carries), \"Planned for X, not deployed yet\", card counts, the last change on develop and the object's own files. The badge is focusable only to read that tooltip.\n\nDo: pass the entry the API returned; reuse the badge on every card, page and list that shows a product state.\nDo not: derive a product state in the page or set one by hand.\n\n## Example\n\n```ts\nreadonly entry = productState.documents[0];\n\n<sui-product-state-badge [value]=\"entry\"></sui-product-state-badge>\n```\n",
  "overlay": false
},
  component: ProductStateBadgeComponent,
};
