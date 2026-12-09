# product-state-badge

Use `import { ProductStateBadgeComponent } from '@studio/ui'` and `<sui-product-state-badge>`.

Purpose: the one product-state badge (AGT-4785). It shows how far an object has reached in delivery, derived from `GET /api/product-state` and never set by hand: "Live on Production · 0.9.5", "Released · 0.9.5", "On develop", "Planned", "Changed on develop, not released" or "No delivery". Documents add "n of m live" while their cards are mixed.

Inputs: value (one entry of the product-state response), compact, testId. `product-state.ts` exports the types and the label, tone and tooltip functions.

States: live, released, on-develop, changed-after-release, planned, document-mixed, compact. See the adjacent `product-state-badge.catalogue.ts` for reproducible inputs.

Tooltip: the label, then one line per environment (live since, release version and the product version it carries), "Planned for X, not deployed yet", card counts, the last change on develop and the object's own files. The badge is focusable only to read that tooltip.

Do: pass the entry the API returned; reuse the badge on every card, page and list that shows a product state.
Do not: derive a product state in the page or set one by hand.

## Example

```ts
readonly entry = productState.documents[0];

<sui-product-state-badge [value]="entry"></sui-product-state-badge>
```
