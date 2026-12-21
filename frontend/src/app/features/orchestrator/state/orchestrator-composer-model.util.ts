import type { ChatCliOption, ChatModelSelection } from 'coding-agent-chat/core';
import type { CliModelInfo } from '../../cli';
import { CLI_TYPES, type CliType } from '../../../models/task.model';
import { cliTypeIcon, cliTypeLabel } from '../../../services/format.util';
import type { ChatModelAllowList, ChatModelAllowListEntry } from '../models/orchestrator.model';

export const NOT_ALLOWED_REASON = 'Not on the chat model allow-list';

/** Studio CLI type for an allow-list CLI name; Antigravity (`agy`) runs as `gemini`. */
export function normalizeChatCli(cliType: string | null | undefined): string {
  const cli = (cliType ?? '').trim().toLowerCase();
  return cli === 'agy' ? 'gemini' : cli;
}

export function allowListEntry(list: ChatModelAllowList | null, cliType: string | null | undefined):
  ChatModelAllowListEntry | null {
  const cli = normalizeChatCli(cliType);
  return list?.entries.find(entry => normalizeChatCli(entry.cliType) === cli) ?? null;
}

/** Same matching as the backend `ChatModelPolicy`: exact ids, or a prefix ending in `*`. */
export function modelAllowed(entry: ChatModelAllowListEntry | null, model: string): boolean {
  const id = model.toLowerCase();
  return !!entry?.models.some(allowed => allowed.endsWith('*')
    ? id.startsWith(allowed.slice(0, -1).toLowerCase())
    : allowed.toLowerCase() === id);
}

/** Every Studio CLI, with the allow-list reason on the CLIs the chat may not use. */
export function composerCliOptions(list: ChatModelAllowList | null): ChatCliOption[] {
  return CLI_TYPES.map(cliType => ({
    id: cliType,
    label: cliTypeLabel(cliType),
    icon: cliTypeIcon(cliType),
    ...(list && !allowListEntry(list, cliType) ? { disabledReason: NOT_ALLOWED_REASON } : {}),
  }));
}

/**
 * The picker rows of one CLI: every listed model id, plus every catalogue
 * model a listed prefix allows. Catalogue facts (label, availability,
 * reasoning ladder) apply where the catalogue knows the model; efforts are
 * cut to the ones the list allows.
 */
export function allowedCatalog(
  list: ChatModelAllowList | null,
  cliType: string,
  models: readonly CliModelInfo[],
): CliModelInfo[] {
  const entry = allowListEntry(list, cliType);
  if (!list || !entry) return [];
  const known = new Map(models.map(model => [model.id.toLowerCase(), model] as const));
  const ids = [
    ...entry.models.filter(model => !model.endsWith('*')),
    ...models.filter(model => modelAllowed(entry, model.id)).map(model => model.id),
  ];
  const rows = new Map<string, CliModelInfo>();
  for (const id of ids) {
    const key = id.toLowerCase();
    const catalogued = known.get(key);
    if (rows.has(key) || catalogued?.available === false) continue;
    const levels = allowedLevels(entry, catalogued?.thinkingLevels);
    const isDefault = normalizeChatCli(list.default.cliType) === entry.cliType && list.default.model.toLowerCase() === key;
    rows.set(key, {
      id: catalogued?.id ?? id,
      label: catalogued?.label || id,
      multiplier: catalogued?.multiplier ?? null,
      vendor: catalogued?.vendor ?? null,
      isDefault,
      available: true,
      deprecated: catalogued?.deprecated ?? false,
      thinkingLevels: levels,
      defaultThinkingLevel: defaultLevel(levels, isDefault ? list.default.thinkingLevel : catalogued?.defaultThinkingLevel),
    });
  }
  return [...rows.values()];
}

/**
 * The selection a send carries. An explicit choice stays while the list
 * allows it; otherwise the list default applies. Before the list is read
 * the selection is empty, so the backend applies its default.
 */
export function resolveComposerSelection(
  list: ChatModelAllowList | null,
  explicit: ChatModelSelection | null,
): ChatModelSelection {
  if (!list) return { cliType: '', model: '', thinkingLevel: null };
  const explicitEntry = explicit ? allowListEntry(list, explicit.cliType) : null;
  const requested = explicit && explicitEntry && modelAllowed(explicitEntry, explicit.model)
    ? { ...explicit, cliType: explicitEntry.cliType }
    : { ...list.default, cliType: normalizeChatCli(list.default.cliType) };
  const entry = allowListEntry(list, requested.cliType);
  const levels = entry?.thinkingLevels ?? [];
  const defaultThinking = requested.cliType === normalizeChatCli(list.default.cliType) ? list.default.thinkingLevel : null;
  return {
    cliType: requested.cliType,
    model: requested.model,
    thinkingLevel: levels.length === 0 ? null
      : requested.thinkingLevel && levels.includes(requested.thinkingLevel) ? requested.thinkingLevel
        : defaultLevel(levels, defaultThinking),
  };
}

/** True when the CLI type is one the Studio catalogue store knows. */
export function isCatalogCli(cliType: string): cliType is CliType {
  return (CLI_TYPES as string[]).includes(cliType);
}

function allowedLevels(entry: ChatModelAllowListEntry, catalogued: readonly string[] | undefined): string[] {
  if (!catalogued || catalogued.length === 0) return [...entry.thinkingLevels];
  return entry.thinkingLevels.filter(level => catalogued.includes(level));
}

function defaultLevel(levels: readonly string[], preferred: string | null | undefined): string | null {
  return preferred && levels.includes(preferred) ? preferred : levels[0] ?? null;
}
