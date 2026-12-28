// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { TFunction } from 'i18next';
import { PERSISTENT_PREFILL_SERVICES } from '@components/features/prefill/persistentPrefillConstants';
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

/** Every service a rule covers, named in full: a rule's title says what the rule covers. */
export const serviceNames = (services: readonly string[], t: TFunction): string =>
  services.length === 0
    ? t('management.sections.clients.allServices')
    : PERSISTENT_PREFILL_SERVICES.filter((item) => services.includes(item.service))
        .map((item) => t(item.labelKey))
        .join(', ');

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
 * A row's draft after a mode pick. A pick answers a change another session made, so it moves the
 * point the row is judged from to the rules stored now.
 */
export const editRow = (row: RuleRowEntry, mode: RuleMode): RuleRowDraft => ({
  origin: row.origin,
  startedFrom: serializeRules(row.stored),
  mode
});

/**
 * A draft kept through its pane's own Save. That Save's answer is no change made elsewhere, so a
 * draft judged from the rules the Save was built from is judged from the answer instead; a draft
 * that already disagreed with those rules keeps its point, so its review still shows.
 */
export const rebaseDraft = (
  draft: RuleRowDraft,
  sentFrom: ClientExclusionRule[],
  saved: ClientExclusionRule[]
): RuleRowDraft =>
  draft.startedFrom === serializeRules(rulesAt(sentFrom, draft.origin))
    ? { ...draft, startedFrom: serializeRules(rulesAt(saved, draft.origin)) }
    : draft;

/**
 * What saving one row writes, or null when the row is untouched. The rule keeps the identity it
 * was read with, its services included.
 */
export const rowChange = (row: RuleRowEntry): RuleChange | null => {
  const draft = row.draft;
  if (draft === null) return null;
  return {
    from: row.origin,
    to: draft.mode === 'count' ? null : { ...row.origin, mode: draft.mode }
  };
};

/**
 * Whether another session changed or removed the rules a row's draft started from. A stored rule
 * that already is the row's pick leaves nothing to save, so it needs no review: it is also what the
 * row's own Save stored when its answer was lost.
 */
export const changedElsewhere = (row: RuleRowEntry): 'changed' | 'removed' | null => {
  if (row.draft === null) return null;
  const { mode, startedFrom } = row.draft;
  const stored = serializeRules(row.stored);
  const picked = serializeRules(mode === 'count' ? [] : [{ ...row.origin, mode }]);
  if (stored === startedFrom || stored === picked) return null;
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
