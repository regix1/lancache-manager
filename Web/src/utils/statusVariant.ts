// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { StatusLevel } from '@components/ui/Badge.types';
import type { StatusCheckDomainResult, StatusCheckProtocolStatus } from '@services/api.service';
import type { SignalRContextType } from '@contexts/SignalRContext/types';
import type { DaemonSessionHealth } from '@/types/operations';
import type { SessionStatus } from '@components/features/user/types';
import type {
  CheckState,
  ClientProbeStatus,
  RibbonSegmentStatus,
  VerdictKind
} from '@components/features/management/status-check/types';

/**
 * Status value -> the one seriousness level that status is drawn in across every status drawer
 * outside the Status Check (Badge, Alert, StatusDot, notification card/strip, setup icons).
 *
 * Keys are lowercase because callers normalize first: the same state arrives as
 * `Running` from the prefill history and `running` from the operation stream.
 *
 * A status with no row here is outside this vocabulary, so each caller supplies its
 * own fallback rather than the map guessing on its behalf.
 *
 * A run or session stopped by the user (`canceled`, `stopped`) is not a fault,
 * so it is gray and red keeps meaning something broke.
 *
 * A skipped run did nothing because there was nothing to do or it was put off, so it is gray too;
 * a run that could not start because something is missing ends failed on the server and is red.
 *
 * `warning` is the modifier key for partial-warning states (a completed run with a warning, a
 * recovering active run, a run finished with some games failed).
 *
 * Event lifecycle (`active` / `upcoming` / `past`) is a separate vocabulary and is
 * deliberately not folded in here.
 */
export const VARIANT_BY_STATUS: Record<string, StatusLevel> & {
  readonly queued: 'waiting';
  readonly running: 'info';
  readonly downloading: 'info';
  readonly canceling: 'info';
  readonly completed: 'success';
  readonly failed: 'error';
  readonly canceled: 'neutral';
  readonly stopped: 'neutral';
  readonly stalled: 'warning';
  readonly unknown: 'neutral';
  readonly needssignin: 'warning';
  readonly outdated: 'warning';
  readonly repairing: 'repairing';
  readonly skipped: 'neutral';
  readonly orphaned: 'neutral';
  readonly cleaned: 'neutral';
  readonly evicted: 'error';
  readonly revoked: 'error';
  readonly expired: 'warning';
  readonly warning: 'warning';
} = {
  queued: 'waiting',
  running: 'info',
  downloading: 'info',
  canceling: 'info',
  completed: 'success',
  failed: 'error',
  canceled: 'neutral',
  stopped: 'neutral',
  stalled: 'warning',
  unknown: 'neutral',
  needssignin: 'warning',
  outdated: 'warning',
  repairing: 'repairing',
  skipped: 'neutral',
  orphaned: 'neutral',
  cleaned: 'neutral',
  evicted: 'error',
  revoked: 'error',
  expired: 'warning',
  warning: 'warning'
};

/**
 * Literal background, icon, and text utility classes per status level used by setup wizard
 * steps so status surfaces follow VARIANT_BY_STATUS without Tailwind purging dynamic names.
 */
type SurfaceStatusLevel = Exclude<StatusLevel, 'repairing'>;

export const STATUS_SURFACE_CLASSES: Record<
  SurfaceStatusLevel,
  { readonly bg: string; readonly icon: string; readonly text: string }
> = {
  success: { bg: 'bg-themed-success', icon: 'icon-success', text: 'text-themed-success' },
  info: { bg: 'bg-themed-info', icon: 'icon-info', text: 'text-themed-info' },
  warning: { bg: 'bg-themed-warning', icon: 'icon-warning', text: 'text-themed-warning' },
  error: { bg: 'bg-themed-error', icon: 'icon-error', text: 'text-themed-error' },
  neutral: { bg: 'bg-themed-secondary', icon: 'icon-neutral', text: 'text-themed-muted' },
  waiting: { bg: 'bg-themed-waiting', icon: 'icon-waiting', text: 'text-themed-waiting' }
};

/**
 * Status Check seriousness levels, one typed record per Status Check union.
 * Kept separate from VARIANT_BY_STATUS because `pending`, `inconclusive`, and `blocked`
 * belong to Status Check vocabularies rather than operation run states.
 */
export const CLIENT_PROBE_LEVEL: Record<ClientProbeStatus, StatusLevel> = {
  checking: 'neutral',
  intercepted: 'success',
  inconclusive: 'warning',
  unreachable: 'error',
  blocked: 'info'
};

/** The levels a `StatusDot` draws; a dot has no queued or repairing look. */
export type StatusDotLevel = Exclude<
  StatusLevel,
  typeof VARIANT_BY_STATUS.queued | typeof VARIANT_BY_STATUS.repairing
>;

/** Live presence of a signed-in session: online now, idle for a while, or gone quiet. */
export const PRESENCE_LEVEL: Record<SessionStatus, StatusDotLevel> = {
  active: 'success',
  away: 'warning',
  inactive: 'neutral'
};

/** A prefill ban still in force, or one an admin lifted. */
export const BAN_LEVEL: Record<'active' | 'lifted', StatusDotLevel> = {
  active: 'error',
  lifted: 'neutral'
};

/**
 * The Header's trouble dots, keyed by what the Header tests: the socket state, the stale-data flag,
 * the prefill session list's failed read, and an unhealthy prefill session's health. A connected,
 * healthy app has no key here and draws no dot. A failed session list read stays amber: the app
 * cannot tell the sessions' health, which is worth a look, unlike a gray unknown run.
 */
export const CONNECTION_LEVEL: Record<
  | Exclude<SignalRContextType['connectionState'], 'connected' | 'connecting'>
  | 'dataStale'
  | 'prefillLoadFailed'
  | Exclude<DaemonSessionHealth, 'Running'>,
  StatusDotLevel
> = {
  disconnected: 'error',
  reconnecting: 'warning',
  dataStale: 'warning',
  prefillLoadFailed: 'warning',
  Failed: VARIANT_BY_STATUS.failed,
  Stalled: VARIANT_BY_STATUS.stalled,
  NeedsSignIn: VARIANT_BY_STATUS.needssignin
};

export const RIBBON_SEGMENT_LEVEL: Record<RibbonSegmentStatus, StatusLevel> = {
  resolved: 'success',
  partial: 'warning',
  unresolved: 'error',
  unverified: 'info',
  disabled: 'neutral',
  pending: 'neutral',
  scanning: 'info',
  scanned: 'info'
};

export const DOMAIN_STATUS_LEVEL: Record<StatusCheckDomainResult['status'], StatusLevel> = {
  resolved: 'success',
  mismatched: 'warning',
  unresolved: 'error',
  unverified: 'info',
  blocked: 'neutral'
};

export const PROTOCOL_STATUS_LEVEL: Record<StatusCheckProtocolStatus, StatusLevel> = {
  bothUsable: 'info',
  httpUsable: 'info',
  httpsOnlyCandidate: 'warning',
  notRun: 'neutral',
  inconclusive: 'neutral'
};

export const CHECK_STATE_LEVEL: Record<CheckState, StatusLevel> = {
  pass: 'success',
  warn: 'warning',
  fail: 'error',
  info: 'info',
  blocked: 'neutral',
  neutral: 'neutral'
};

export const VERDICT_KIND_LEVEL: Record<VerdictKind, StatusLevel> = {
  all: 'success',
  partial: 'warning',
  none: 'error',
  cantVerify: 'warning',
  allDisabled: 'neutral'
};
