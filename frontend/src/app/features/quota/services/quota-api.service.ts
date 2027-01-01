import type { CodexChoice, CodexSettings } from '../models/codex-runs';
import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import type { QuotaReport, QuotaSnapshot } from '../models/quota.model';
import type { QuotaHistoryResponse } from '../models/quota-history.model';

export interface QuotaPace {
  mode: 'steady' | 'useBy' | 'unpaced';
  useBy?: string | null;
}

export interface WindowPaceStatus {
  cliType: string;
  windowLabel: string;
  pace: QuotaPace;
  at: string;
  allowedPct: number;
  usedPct: number | null;
  suspicious: boolean;
}

export interface CliModelRouteProfile {
  cliType: string;
  primaryModel: string | null;
  primaryThinkingLevel: string | null;
  fallbackCliType: string | null;
  fallbackModel: string | null;
  fallbackThinkingLevel: string | null;
  /** True when the fallback fields came from the equivalence catalogue
   *  (AGT-2751) rather than an explicit operator save via `setModelRoute`. */
  isFallbackDerived?: boolean;
  catalogueVersion?: string | null;
}

export interface CliModelFallbackRoute {
  fromCliType: string;
  fromModel: string;
  fromThinkingLevel: string | null;
  toCliType: string;
  toModel: string;
  toThinkingLevel: string | null;
  source: 'catalogue' | 'override';
  catalogueVersion: string | null;
  fromInputPerMTok: number | null;
  fromOutputPerMTok: number | null;
  toInputPerMTok: number | null;
  toOutputPerMTok: number | null;
  capabilityClass: string;
  reroutable: boolean;
}

export interface CliFallbackState {
  cliType: string;
  state: 'normal' | 'fallback-preferred' | 'fallback-active';
  activeSince: string | null;
  preferenceExpiresAt: string | null;
  windows: { label: string; usedPct: number | null; capPct: number; resetAt: string | null }[];
}

export interface CliModelRoutesResponse {
  profiles: Record<string, CliModelRouteProfile>;
  routes: CliModelFallbackRoute[];
  catalogueVersion: string;
  states: Record<string, CliFallbackState>;
  callersCannotReroute: { caller: string; cliType: string; reason: string }[];
}

export interface EffectiveModelSelection {
  consumer: string;
  stepId: string | null;
  configured: { cliType: string; model: string | null; thinkingLevel: string | null };
  effective: { cliType: string; model: string | null; thinkingLevel: string | null } | null;
  rule: 'consumer-default' | 'operator-switch' | 'quota-cap' | 'pin' | 'team-member-category';
  reason: string | null;
  teamMemberRouting?: { category: string; releaseDate: string | null; pricePerMillion: number | null; reason: string };
}

export interface SelectionRoute { cliType: string; model: string | null; thinkingLevel: string | null }
export interface ActiveModelSwitch {
  id: string;
  at: string;
  kind: string;
  consumer: string;
  project: string | null;
  taskKey: string | null;
  from: SelectionRoute;
  to: SelectionRoute;
  rule: string;
  returnToPrimaryAt: string | null;
}
export interface ModelSelectionEvent extends ActiveModelSwitch {
  host: string | null;
  pipelineType: string | null;
  stepId: string | null;
  attemptId: string | null;
  round: number | null;
  reason: string;
  evidence: { excerpt: string | null; classifierKind: string | null } | null;
  quota: { provider: string | null; window: string | null; usedPct: number | null;
    capPct: number | null; projectedPct: number | null; resetAt: string | null;
    snapshotAgeSeconds: number | null } | null;
}
export interface ModelSelectionEventPage { events: ModelSelectionEvent[]; nextCursor: string | null }
export interface ConsumerPolicyRoute { cli: string; model: string | null; thinking: string | null }
export interface ConsumerModelPolicy {
  category?: string | null;
  primary: ConsumerPolicyRoute | null;
  route: string | null;
  fallbacks: ConsumerPolicyRoute[] | 'catalogue' | null;
  sameClassOnly: boolean;
  stickyWithinCard: boolean;
  costGuardFactor: number | null;
}
export interface ModelSelectionPolicy {
  version: number;
  consumers: Record<string, ConsumerModelPolicy>;
  caps: Record<string, Record<string, number>>;
  costGuardFactor: number;
  hysteresis: { returnBelowCapPoints: number; minDwellMinutes: number };
  migration: { inheritedSteps: number; explicitSteps: number; projects: number; applied: boolean };
}

export interface CliQuotaWaitPolicy {
  enabled: boolean;
  thresholdMinutes: number;
}

/** The shared limit of heavy Claude attempts over all hosts (AGT-5482); a null limit means no shared limit. */
export interface ClaudeParallelLimit {
  limit: number | null;
  activeAttempts: number;
  defaultLimit: number;
  minLimit: number;
  maxLimit: number;
  canChange: boolean;
}

export interface ProjectCliQuotaWaitPolicy extends CliQuotaWaitPolicy {
  source: 'project' | 'global';
  projectEnabled: boolean | null;
  projectThresholdMinutes: number | null;
  globalEnabled: boolean;
  globalThresholdMinutes: number;
}

/**
 * Cycle 10d API client for the per-CLI quota / rate-limit endpoints.
 * Lifted out of the TaskService god-service per ADR-0034 so the per-feature
 * HTTP surface is owned by the feature folder.
 *
 * Wraps `/api/cli/quota` (cached + force-refresh) and the per-CLI
 * usage caps endpoints under `/api/cli/quota/caps`.
 */
/** Policy-derived route suggestion for one task (band -> model x thinking-level). */
export interface ModelRoutingRecommendation {
  model: string;
  thinkingLevel: string | null;
  tier: string;
  taskType: string;
  economyDowngraded: boolean;
  policyVersion: string;
  policyWikiPath: string;
}

/** The active routing policy shown in the CLI-models panel. */
export interface ModelRoutingPolicyView {
  economyMode: boolean;
  version: string;
  tiers: { id: string; model: string; thinkingLevel: string | null; estimatedSavingsPercent: number }[];
}

@Injectable({ providedIn: 'root' })
export class QuotaApiService {
  private readonly http = inject(HttpClient);
  private readonly baseUrl = '/api';

  /**
   * Cached snapshot of every CLI's quota windows. Returns immediately
   * with the on-disk snapshot; the backend re-probes stale entries
   * in the background. Use this for the strip + donut surfaces.
   */
  getQuotaReport() {
    return this.http.get<QuotaReport>(`${this.baseUrl}/cli/quota`);
  }

  /**
   * Force a synchronous re-probe of every CLI. Spawns fresh PTYs; takes
   * several seconds. Use this for the strip-level "refresh all" button.
   */
  refreshQuotaAll() {
    return this.http.post<QuotaReport>(`${this.baseUrl}/cli/quota/refresh`, {});
  }

  /**
   * Force a synchronous re-probe of one CLI's quota. Spawns a fresh
   * PTY; takes several seconds. Use this for the per-CLI "↻" button.
   */
  refreshQuotaForCli(cliType: string) {
    return this.http.post<QuotaSnapshot>(
      `${this.baseUrl}/cli/quota/refresh/${cliType}`,
      {},
    );
  }

  /**
   * Recorded quota series of one CLI over the last `hours` (AGT-3001), with the
   * three-hour burn rate and the forecast time of 100 % per window. Store read
   * only; never triggers a probe.
   */
  getQuotaHistory(cliType: string, hours = 48) {
    return this.http.get<QuotaHistoryResponse>(`${this.baseUrl}/cli/quota/history`, {
      params: { cli: cliType, hours },
    });
  }

  /**
   * Per-CLI usage-cap configuration (admin panel). The map shape is
   * `{ defaultCapPct, caps: { [cliType]: { [windowKey]: capPct } } }`.
   */
  getQuotaPaces() {
    return this.http.get<WindowPaceStatus[]>(`${this.baseUrl}/model-selection/policy/pace`);
  }

  setQuotaPace(cli: string, window: string, pace: QuotaPace) {
    return this.http.put<WindowPaceStatus>(
      `${this.baseUrl}/model-selection/policy/pace/${encodeURIComponent(cli)}/${encodeURIComponent(window)}`, pace);
  }

  getQuotaCaps() {
    return this.http.get<{
      defaultCapPct: number;
      caps: Record<string, Record<string, number>>;
    }>(`${this.baseUrl}/cli/quota/caps`);
  }

  /**
   * Update one cap. The runner applies it to later admissions; in-flight work
   * is never interrupted by a cap crossing.
   */
  setQuotaCap(cliType: string, windowLabel: string, capPct: number) {
    return this.http.put<{
      defaultCapPct: number;
      caps: Record<string, Record<string, number>>;
    }>(`${this.baseUrl}/cli/quota/caps`, { cliType, windowLabel, capPct });
  }

  getCodexRuns() {
    return this.http.get<CodexSettings>(`${this.baseUrl}/cli/quota/codex-runs-per-sign-in`);
  }

  setCodexRuns(choice: CodexChoice, version: number) {
    return this.http.put<CodexSettings>(`${this.baseUrl}/cli/quota/codex-runs-per-sign-in`, { ...choice, version });
  }

  getClaudeParallelLimit() {
    return this.http.get<ClaudeParallelLimit>(`${this.baseUrl}/cli/quota/claude-parallel-limit`);
  }

  /** The next claim uses the new value; running attempts are never ended. */
  setClaudeParallelLimit(limit: number | null) {
    return this.http.put<ClaudeParallelLimit>(`${this.baseUrl}/cli/quota/claude-parallel-limit`, { limit });
  }

  getQuotaWaitPolicy() {
    return this.http.get<CliQuotaWaitPolicy>(`${this.baseUrl}/cli/quota/wait-policy`);
  }

  setQuotaWaitPolicy(enabled: boolean, thresholdMinutes: number) {
    return this.http.put<CliQuotaWaitPolicy>(`${this.baseUrl}/cli/quota/wait-policy`, {
      enabled,
      thresholdMinutes,
    });
  }

  getProjectQuotaWaitPolicy(projectName: string) {
    return this.http.get<ProjectCliQuotaWaitPolicy>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/quota-wait-policy`,
    );
  }

  setProjectQuotaWaitPolicy(projectName: string, enabled: boolean | null, thresholdMinutes: number | null) {
    return this.http.put<ProjectCliQuotaWaitPolicy>(
      `${this.baseUrl}/projects/${encodeURIComponent(projectName)}/quota-wait-policy`,
      { enabled, thresholdMinutes },
    );
  }

  getModelRoutes() {
    return this.http.get<CliModelRoutesResponse>(
      `${this.baseUrl}/cli/quota/model-routes`,
    );
  }

  /** Workspace routes, or the routes of one project and pipeline type when scoped. */
  getEffectiveModelSelection(scope: { project?: string; pipelineType?: string } = {}) {
    const params: Record<string, string> = {};
    if (scope.project) params['project'] = scope.project;
    if (scope.pipelineType) params['pipelineType'] = scope.pipelineType;
    return this.http.get<{ routes: EffectiveModelSelection[]; teamMemberCategories?: string[] }>(
      `${this.baseUrl}/model-selection/effective`, { params },
    );
  }

  getSelectionPolicy() {
    return this.http.get<ModelSelectionPolicy>(`${this.baseUrl}/model-selection/policy`);
  }

  getActiveModelSwitches() {
    return this.http.get<ActiveModelSwitch[]>(`${this.baseUrl}/model-selection/active`);
  }

  getModelSelectionEvents(filters: Record<string, string>) {
    return this.http.get<ModelSelectionEventPage>(`${this.baseUrl}/model-selection/events`, { params: filters });
  }

  setConsumerPolicy(consumer: string, setting: ConsumerModelPolicy) {
    // The editor merges a primary edit into the last policy response. Send only the active choice.
    if (consumer === 'one-shot') {
      const explicit = setting.primary !== null || Array.isArray(setting.fallbacks);
      setting = { ...setting, route: explicit ? null : 'token-economy' };
    }
    return this.http.put<ModelSelectionPolicy>(
      `${this.baseUrl}/model-selection/policy/consumers/${encodeURIComponent(consumer)}`, setting);
  }

  setFallbackPreference(cliType: string, preferFallback: boolean) {
    return this.http.put<{ cliType: string; active: boolean; enabledAt: string | null; expiresAt: string | null }>(
      `${this.baseUrl}/cli/quota/fallback-preference`, { cliType, preferFallback },
    );
  }

  setModelRoute(profile: CliModelRouteProfile) {
    return this.http.put<CliModelRouteProfile>(
      `${this.baseUrl}/cli/quota/model-routes`, profile,
    );
  }

  getModelRoutingRecommendation(taskType: string, cliType: string) {
    return this.http.get<ModelRoutingRecommendation>(
      `${this.baseUrl}/cli/model-routing/recommendation`,
      { params: { taskType, cliType } },
    );
  }

  getModelRoutingPolicy() {
    return this.http.get<ModelRoutingPolicyView>(
      `${this.baseUrl}/cli/model-routing/policy`,
    );
  }

  setModelRoutingEconomyMode(enabled: boolean) {
    return this.http.put<{ economyMode: boolean }>(
      `${this.baseUrl}/cli/model-routing/economy-mode`, { enabled },
    );
  }
}
