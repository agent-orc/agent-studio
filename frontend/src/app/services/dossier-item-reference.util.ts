/**
 * Dossier items named in card text (AGT-4756).
 *
 * Card prompts, summaries and results name a Dossier's slices (`ES-3`) and
 * decisions (`ES-D12`, or `D7` inside text that names the Dossier) as plain
 * text. The server index maps each Dossier prefix of one project to its
 * Dossier and each slice to the card created for it; this module finds the
 * tokens in a run of text and resolves them against that index. A token whose
 * prefix is unknown or shared by two Dossiers, a slice the Dossier does not
 * declare, or a decision the document does not contain stays plain text.
 */

export interface DossierItemCard {
  key: string;
  id: string;
  watchPath: string;
  title: string;
  state: string;
}

export interface DossierItemSlice {
  id: string;
  index: number;
  title: string;
  card: DossierItemCard | null;
}

export interface DossierItemDossier {
  id: string;
  key: string | null;
  title: string;
  status: string;
  entryPath: string;
  prefixes: string[];
  slices: DossierItemSlice[];
}

/** `GET /api/projects/{projectName}/dossier-item-references`. */
export interface DossierItemIndex {
  projectName: string;
  dossiers: DossierItemDossier[];
  /** Prefix (upper case) to Dossier id. */
  prefixes: Record<string, string>;
  ambiguousPrefixes: string[];
}

/** `GET /api/projects/{projectName}/workbenches/{id}/decision-references` items. */
export interface DossierDecisionReference {
  code: string;
  prefix: string | null;
  number: number;
  label: string;
  anchor: string | null;
  status: string;
  chosenOption: string | null;
  chosenBy: 'operator' | 'document' | 'recommendation' | 'implementation' | null;
}

export type DossierItemTarget =
  | { kind: 'slice'; token: string; projectName: string; dossier: DossierItemDossier; slice: DossierItemSlice }
  | { kind: 'decision'; token: string; projectName: string; dossier: DossierItemDossier; decision: DossierDecisionReference }
  | { kind: 'dossier'; token: string; projectName: string; dossier: DossierItemDossier };

export interface DossierItemOccurrence {
  start: number;
  end: number;
  target: DossierItemTarget;
}

export interface DossierItemResolveOptions {
  /** Decisions per Dossier id. A Dossier missing here is reported in `needsDecisions`. */
  decisions: ReadonlyMap<string, readonly DossierDecisionReference[]>;
  /** Also link Dossier keys (`AGT-W3466`). Off where the Dossier chip already does. */
  includeDossierKeys?: boolean;
  /** Text around the run, such as the whole paragraph, used to see which Dossier it names. */
  context?: string;
}

export interface DossierItemResolution {
  occurrences: DossierItemOccurrence[];
  /** Dossiers whose decisions must load before their decision ids can resolve. */
  needsDecisions: Set<string>;
}

/** `ES-3`, `ES-D12`: prefix, optional `D`, number. Upper case only, as Dossiers write them. */
const PREFIXED_PATTERN = /(^|[^A-Za-z0-9_-])([A-Z][A-Z0-9]{0,5})-(D?)(\d+)(?=$|[^A-Za-z0-9_-])/g;
/** `D7` without a prefix. */
const BARE_DECISION_PATTERN = /(^|[^A-Za-z0-9_-])D(\d+)(?=$|[^A-Za-z0-9_-])/g;
const DOSSIER_KEY_PATTERN = /(^|[^A-Za-z0-9_-])([A-Z][A-Z0-9]{1,5}-W\d+)(?=$|[^A-Za-z0-9_-])/g;

export function resolveDossierItems(
  text: string,
  index: DossierItemIndex,
  options: DossierItemResolveOptions,
): DossierItemResolution {
  const needsDecisions = new Set<string>();
  const occurrences: DossierItemOccurrence[] = [];
  const byId = new Map(index.dossiers.map(dossier => [dossier.id, dossier]));
  const named = new Set<string>();

  for (const match of matches(text, PREFIXED_PATTERN)) {
    const [prefix, decisionMark, digits] = [match.groups[0], match.groups[1], match.groups[2]];
    const dossier = byId.get(index.prefixes[prefix] ?? '');
    if (!dossier) continue;
    named.add(dossier.id);
    const target = decisionMark
      ? decisionTarget(dossier, Number(digits), prefix, match.token, index.projectName, options, needsDecisions)
      : sliceTarget(dossier, `${prefix}-${Number(digits)}`, match.token, index.projectName);
    if (target) occurrences.push({ start: match.start, end: match.end, target });
  }

  const context = options.context ?? text;
  for (const dossier of namedDossiers(context, index)) named.add(dossier.id);
  if (options.context !== undefined) {
    for (const match of matches(context, PREFIXED_PATTERN)) {
      const id = index.prefixes[match.groups[0]];
      if (id) named.add(id);
    }
  }
  for (const match of matches(text, DOSSIER_KEY_PATTERN)) {
    const dossier = index.dossiers.find(item => item.key?.toUpperCase() === match.groups[0]);
    if (!dossier || !options.includeDossierKeys) continue;
    occurrences.push({
      start: match.start, end: match.end,
      target: { kind: 'dossier', token: match.token, projectName: index.projectName, dossier },
    });
  }

  // A bare `D7` is only a decision inside text that names exactly one Dossier.
  if (named.size === 1) {
    const dossier = byId.get([...named][0])!;
    for (const match of matches(text, BARE_DECISION_PATTERN)) {
      const target = decisionTarget(dossier, Number(match.groups[0]), null, match.token,
        index.projectName, options, needsDecisions);
      if (target) occurrences.push({ start: match.start, end: match.end, target });
    }
  }

  return { occurrences: withoutOverlaps(occurrences), needsDecisions };
}

/** The Dossier view's anchor for a target, if the target has one. */
export function dossierItemAnchor(target: DossierItemTarget): string | null {
  if (target.kind === 'decision') return target.decision.anchor;
  if (target.kind === 'slice') return 'implementation';
  return null;
}

function sliceTarget(
  dossier: DossierItemDossier,
  id: string,
  token: string,
  projectName: string,
): DossierItemTarget | null {
  const slice = dossier.slices.find(item => item.id === id);
  return slice ? { kind: 'slice', token, projectName, dossier, slice } : null;
}

function decisionTarget(
  dossier: DossierItemDossier,
  number: number,
  prefix: string | null,
  token: string,
  projectName: string,
  options: DossierItemResolveOptions,
  needsDecisions: Set<string>,
): DossierItemTarget | null {
  const decisions = options.decisions.get(dossier.id);
  if (!decisions) {
    needsDecisions.add(dossier.id);
    return null;
  }
  const decision = pickDecision(decisions, number, prefix ?? null, dossier.prefixes);
  return decision ? { kind: 'decision', token, projectName, dossier, decision } : null;
}

/**
 * The document's decision with this number. A prefixed token matches the same
 * prefix or a decision the document writes without one; a bare token matches
 * only when the number is unique, or unique among the Dossier's own prefixes.
 */
function pickDecision(
  decisions: readonly DossierDecisionReference[],
  number: number,
  prefix: string | null,
  ownPrefixes: readonly string[],
): DossierDecisionReference | null {
  const sameNumber = decisions.filter(item => item.number === number);
  if (prefix) {
    return sameNumber.find(item => item.prefix === prefix)
      ?? (sameNumber.length === 1 && sameNumber[0].prefix === null ? sameNumber[0] : null);
  }
  if (sameNumber.length === 1) return sameNumber[0];
  const own = sameNumber.filter(item => item.prefix === null || ownPrefixes.includes(item.prefix));
  return own.length === 1 ? own[0] : null;
}

/** Dossiers a text names by key, entry path or folder. */
function namedDossiers(text: string, index: DossierItemIndex): DossierItemDossier[] {
  const keys = new Set(matches(text, DOSSIER_KEY_PATTERN).map(match => match.groups[0]));
  const lower = text.toLowerCase();
  return index.dossiers.filter(dossier => {
    if (dossier.key && keys.has(dossier.key.toUpperCase())) return true;
    const entry = dossier.entryPath.toLowerCase();
    const folder = entry.slice(0, entry.lastIndexOf('/') + 1);
    return !!entry && (lower.includes(entry) || (folder.length > 1 && lower.includes(folder)));
  });
}

interface TokenMatch { start: number; end: number; token: string; groups: string[] }

function matches(text: string, pattern: RegExp): TokenMatch[] {
  const result: TokenMatch[] = [];
  pattern.lastIndex = 0;
  let match: RegExpExecArray | null;
  while ((match = pattern.exec(text))) {
    const start = match.index + match[1].length;
    const token = match[0].slice(match[1].length);
    if (insidePathOrUrl(text, start)) continue;
    result.push({ start, end: start + token.length, token, groups: match.slice(2) });
  }
  return result;
}

/** A token inside a path, ref, query or URL is data, not a reference. */
function insidePathOrUrl(text: string, start: number): boolean {
  const before = text.slice(0, start);
  const wordStart = Math.max(before.lastIndexOf(' '), before.lastIndexOf('\n'), before.lastIndexOf('\t')) + 1;
  const nextSpace = text.slice(start).search(/\s/);
  const word = text.slice(wordStart, nextSpace < 0 ? text.length : start + nextSpace);
  return /[\\/=`]|https?:/.test(word);
}

function withoutOverlaps(occurrences: DossierItemOccurrence[]): DossierItemOccurrence[] {
  const result: DossierItemOccurrence[] = [];
  for (const occurrence of occurrences.sort((left, right) => left.start - right.start)) {
    const last = result[result.length - 1];
    if (last && occurrence.start < last.end) continue;
    result.push(occurrence);
  }
  return result;
}
