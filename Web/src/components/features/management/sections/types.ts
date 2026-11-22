import type { PersistentPrefillServiceId } from '@components/features/prefill/persistentPrefillTypes';
import type {
  ClientExclusionMode,
  ClientExclusionRule,
  ClientExclusionTraffic,
  ClientGroup
} from '../../../../types';

/** What a rule does to an address's traffic. Count is no stored rule at all. */
export type RuleMode = ClientExclusionMode | 'count';

/**
 * A rule without its mode: the address (empty for Any address), the traffic and the services.
 * Rows are matched by this, never by the stored rule key, because another session may change the
 * mode of the rule a row is editing.
 */
export type RuleIdentity = Pick<ClientExclusionRule, 'ip' | 'traffic' | 'services'>;

/** The traffic a rule covers and, for prefill traffic, its services: one row of a Stats section. */
export type RuleKind = Omit<RuleIdentity, 'ip'>;

/** One address under a traffic row's "Per-address settings", with its own mode. */
export interface RuleAddressEntry {
  ip: string;
  /** The host name when one is known, else the address. */
  label: string;
  /** Null while the address holds two modes for the row's kind. */
  mode: RuleMode | null;
  /** What another session did to this address's rule, when it did something. */
  line: string | null;
  onPick: (mode: RuleMode) => void;
}

/** One rule row's unsaved edit. */
export interface RuleRowDraft {
  /** The identity the row was drawn for, kept so the row stays drawn if the rule disappears. */
  origin: RuleIdentity;
  /** A row added in this pane, which nothing stores yet. */
  added: boolean;
  /** The stored rules of the row's identity when the edit began, serialized, so a reload that
   *  changed them is noticed before a Save writes over it. */
  startedFrom: string;
  traffic: ClientExclusionTraffic;
  services: PersistentPrefillServiceId[];
  mode: RuleMode | 'removed';
}

/** One row of a pane's rule list: a stored identity, or a row added in this pane. */
export interface RuleRowEntry {
  key: string;
  origin: RuleIdentity;
  added: boolean;
  stored: ClientExclusionRule[];
  draft: RuleRowDraft | null;
}

/** What a Save writes for one identity: every stored rule with `from`'s identity goes, `to` is added. */
export interface RuleChange {
  from: RuleIdentity;
  to: ClientExclusionRule | null;
}

/** Runs one pane's rule PUT in the page's chain; null when nothing was sent (mock mode). */
export type SaveRules = (changes: RuleChange[]) => Promise<ClientExclusionRule[] | null>;

export type ClientsFilter = 'all' | 'named' | 'unnamed' | 'notCounted';

/** One client of the list: a nickname with its addresses, or one unnamed address. */
export interface ClientEntry {
  pick: ClientsPick;
  key: string;
  group: ClientGroup | null;
  ips: string[];
}

/** What the detail pane shows. A new entry keeps its own key through both writes of its save. */
export type ClientsPick =
  | { kind: 'group'; id: number }
  | { kind: 'address'; ip: string }
  | { kind: 'new'; key: string; ips: string[] }
  | { kind: 'prefill' }
  | { kind: 'hostnames' };
