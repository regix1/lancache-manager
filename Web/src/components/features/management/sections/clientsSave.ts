import type { TFunction } from 'i18next';
import { PERSISTENT_PREFILL_SERVICES } from '@components/features/prefill/persistentPrefillConstants';
import type { PersistentPrefillServiceId } from '@components/features/prefill/persistentPrefillTypes';
import type { ClientExclusionRule } from '../../../../types';
import type {
  RuleChange,
  RuleIdentity,
  RuleKind,
  RuleMode,
  RuleRowDraft,
  RuleRowEntry
} from './types';

/** The three modes in the order every mode control shows them. */
export const RULE_MODES: readonly RuleMode[] = ['count', 'exclude', 'hide'];

export const MODE_LABEL_KEYS: Readonly<Record<RuleMode, string>> = {
  count: 'management.sections.clients.modeCount',
  exclude: 'management.sections.clients.modeExclude',
  hide: 'management.sections.clients.modeHide'
};

export const MODE_TOOLTIP_KEYS: Readonly<Record<RuleMode, string>> = {
  count: 'management.sections.clients.modeCountTooltip',
  exclude: 'management.sections.clients.modeExcludeTooltip',
  hide: 'management.sections.clients.modeHideTooltip'
};

// Two names still read at a glance; past that the count says more than a cut-off list.
const NAMED_SERVICES_MAX = 2;

/** Every service a rule covers, named in full: a rule's title says what the rule covers. */
export const serviceNames = (services: readonly string[], t: TFunction): string =>
  services.length === 0
    ? t('management.sections.clients.allServices')
    : PERSISTENT_PREFILL_SERVICES.filter((item) => services.includes(item.service))
        .map((item) => t(item.labelKey))
        .join(', ');

/** The services a rule covers, named: never "All services" for a rule limited to some. */
export const servicesLabel = (services: readonly string[], t: TFunction): string =>
  services.length > NAMED_SERVICES_MAX
    ? t('management.sections.clients.serviceCount', { count: services.length })
    : serviceNames(services, t);

// The services part of the server's rule key: sorted and joined with ','. Every key here builds
// it through this one function, so they never drift from the server's.
const servicesKey = (services: readonly string[]): string => [...services].sort().join(',');

// The server's rule key, field for field (mode, traffic, address, services key), so a list the
// server deduped compares equal to the one that was sent.
const ruleKey = (rule: ClientExclusionRule): string =>
  [rule.mode, rule.traffic, rule.ip, servicesKey(rule.services)].join('|');

// Sorted by the whole rule, so the same rules in another order compare equal: two rules for one
// address would otherwise keep their order under an address sort, and removing and re-adding one
// would read as an unsaved change.
export const serializeRules = (rules: ClientExclusionRule[]): string =>
  rules.map(ruleKey).sort().join('|');

// The rule key without its mode. Another session may change a rule's mode, so a row that keyed on
// the mode would lose its draft, or save beside the changed rule instead of replacing it.
export const identityKey = (identity: RuleIdentity): string =>
  [identity.traffic, identity.ip, servicesKey(identity.services)].join('|');

/** A services pick a pane turned down because another of its rows holds that set. */
export interface ServicesPick {
  rowKey: string;
  services: PersistentPrefillServiceId[];
}

/** Whether `taken` already holds the service set `services`, in any order. */
export const servicesTaken = (
  taken: readonly PersistentPrefillServiceId[][],
  services: readonly PersistentPrefillServiceId[]
): boolean => {
  const key = servicesKey(services);
  return taken.some((set: PersistentPrefillServiceId[]) => servicesKey(set) === key);
};

/**
 * The service set a new prefill row starts on: All services, else the first single service no row
 * holds; null when every one of them is held. A row on a held set would replace that rule on Save.
 */
export const firstFreeServices = (
  taken: readonly PersistentPrefillServiceId[][]
): PersistentPrefillServiceId[] | null =>
  [[], ...PERSISTENT_PREFILL_SERVICES.map((item) => [item.service])].find(
    (services: PersistentPrefillServiceId[]) => !servicesTaken(taken, services)
  ) ?? null;

/** The first service set two of `sets` hold, or null when every set is held once. */
export const sharedServices = (
  sets: readonly PersistentPrefillServiceId[][]
): PersistentPrefillServiceId[] | null =>
  sets.find((services: PersistentPrefillServiceId[], index: number) =>
    servicesTaken(sets.slice(0, index), services)
  ) ?? null;

export const rulesAt = (
  rules: ClientExclusionRule[],
  identity: RuleIdentity
): ClientExclusionRule[] => {
  const key = identityKey(identity);
  return rules.filter((rule: ClientExclusionRule) => identityKey(rule) === key);
};

/**
 * The whole list a rule PUT sends: the baseline with every rule of a changed identity taken out and
 * each change's rule put in. The server replaces its list with this and checks no version, so every
 * rule no change names is sent exactly as it was loaded, and one identity never ends up holding two
 * modes after a save that touched it.
 */
export const buildRuleList = (
  baseline: ClientExclusionRule[],
  changes: RuleChange[]
): ClientExclusionRule[] => {
  // Every identity a row leaves is taken out before any row's rule is put in, so a row moving onto
  // the identity another row leaves keeps its rule in whichever order the rows come.
  const touched = new Set<string>(changes.map((change: RuleChange) => identityKey(change.from)));
  const added = new Map<string, ClientExclusionRule>();
  for (const change of changes) {
    if (change.to !== null) {
      const toKey = identityKey(change.to);
      touched.add(toKey);
      added.set(toKey, change.to);
    }
  }
  return [
    ...baseline.filter((rule: ClientExclusionRule) => !touched.has(identityKey(rule))),
    ...added.values()
  ];
};

/**
 * How many of `ips` hold each mode for one traffic kind and service set. An address with no rule
 * counts as Count; an address holding two modes counts under both, which makes the control Mixed.
 */
export const memberModes = (
  rules: ClientExclusionRule[],
  ips: string[],
  kind: RuleKind
): Map<RuleMode, number> => {
  const counts = new Map<RuleMode, number>();
  for (const ip of ips) {
    const stored = rulesAt(rules, { ...kind, ip });
    const modes: RuleMode[] =
      stored.length === 0
        ? ['count']
        : [...new Set(stored.map((rule: ClientExclusionRule) => rule.mode))];
    for (const mode of modes) {
      counts.set(mode, (counts.get(mode) ?? 0) + 1);
    }
  }
  return counts;
};

/**
 * A pane's rule rows: one per stored identity `include` keeps, then one per draft whose identity
 * the list no longer holds (removed by another session, or added in this pane).
 */
export const ruleRows = (
  rules: ClientExclusionRule[],
  include: (rule: ClientExclusionRule) => boolean,
  drafts: Readonly<Record<string, RuleRowDraft>>
): RuleRowEntry[] => {
  const rows = new Map<string, RuleRowEntry>();
  for (const rule of rules) {
    if (!include(rule)) continue;
    const key = identityKey(rule);
    const row = rows.get(key);
    if (row !== undefined) {
      row.stored.push(rule);
      continue;
    }
    rows.set(key, {
      key,
      origin: { ip: rule.ip, traffic: rule.traffic, services: rule.services },
      added: false,
      stored: [rule],
      draft: drafts[key] ?? null
    });
  }
  for (const [key, draft] of Object.entries(drafts)) {
    if (rows.has(key)) continue;
    rows.set(key, { key, origin: draft.origin, added: draft.added, stored: [], draft });
  }
  return [...rows.values()];
};

/**
 * A row's draft after one edit. Picking a mode or removing the row answers a change another
 * session made, so only those move the point the row is judged from; a traffic or services edit
 * keeps it.
 */
export const editRow = (
  row: RuleRowEntry,
  edit: Partial<Pick<RuleRowDraft, 'traffic' | 'services' | 'mode'>>
): RuleRowDraft => {
  const now = serializeRules(row.stored);
  const base: RuleRowDraft = row.draft ?? {
    origin: row.origin,
    added: row.added,
    startedFrom: now,
    traffic: row.origin.traffic,
    services: row.origin.services,
    mode: row.stored.length === 1 ? row.stored[0].mode : 'count'
  };
  return { ...base, ...edit, startedFrom: edit.mode === undefined ? base.startedFrom : now };
};

/** What saving one row writes, or null when the row is untouched. */
export const rowChange = (row: RuleRowEntry): RuleChange | null => {
  const draft = row.draft;
  if (draft === null) return null;
  const target: RuleIdentity = {
    ip: row.origin.ip,
    traffic: draft.traffic,
    services: draft.services
  };
  return {
    // A row added here replaces whatever is stored at the identity it was given.
    from: row.added ? target : row.origin,
    to: draft.mode === 'removed' || draft.mode === 'count' ? null : { ...target, mode: draft.mode }
  };
};

/** Whether another session changed or removed the rules a row's draft started from. */
export const changedElsewhere = (row: RuleRowEntry): 'changed' | 'removed' | null => {
  if (row.draft === null || row.added) return null;
  if (serializeRules(row.stored) === row.draft.startedFrom) return null;
  return row.stored.length === 0 ? 'removed' : 'changed';
};

/** The line a rule's row shows when another session changed or removed it; null when neither. */
export const elsewhereLine = (row: RuleRowEntry, t: TFunction): string | null => {
  const elsewhere = changedElsewhere(row);
  if (elsewhere === 'removed') return t('management.sections.clients.pane.ruleRemovedElsewhere');
  if (elsewhere === 'changed') {
    const modes = [...new Set(row.stored.map((rule: ClientExclusionRule) => rule.mode))];
    return t('management.sections.clients.pane.ruleChangedElsewhere', {
      mode: modes.map((mode: RuleMode) => t(MODE_LABEL_KEYS[mode])).join(' / ')
    });
  }
  return null;
};
