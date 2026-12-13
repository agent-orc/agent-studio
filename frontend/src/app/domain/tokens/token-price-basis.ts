/**
 * Per-model list price basis returned by the TokenEconomy cost API
 * (`/api/token-pricing/calculate`). Mirrors the backend `priceBasis` shape.
 */
export interface TokenPriceBasis {
  inputPerMillion: number;
  outputPerMillion: number;
  cacheReadPerMillion: number;
  cacheWritePerMillion: number;
  currency: string;
  validFrom: string;
  source: string | null;
  note: string | null;
  unconfirmed: boolean;
}
