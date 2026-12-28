// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type {
  StatusCheckResult,
  StatusCheckDomainsSource,
  StatusCheckResolverMode
} from '@services/api.service';
import type { RunWarning } from '@contexts/SignalRContext/types';

// SignalR payloads - keep in sync with the backend StatusCheck* events (camelCase on the wire)

export interface StatusCheckProgressEvent {
  operationId: string;
  completedDomains: number;
  totalDomains: number;
  /** Null on the initial "sweep started" event, before any service is being processed. */
  currentService: string | null;
}

export type StatusCheckCompleteEvent =
  | {
      operationId: string;
      success: true;
      error: null;
      result: StatusCheckResult;
      stageKey: null;
      context: null;
      canceled: false;
    }
  | {
      operationId: string;
      success: false;
      /** English, for logs; the reader sees `stageKey`. */
      error: string;
      result: null;
      stageKey: string;
      context: { errorDetail: string } | null;
      canceled: boolean;
    };

/**
 * A failed sweep or resolver save, kept as its key and its values (or the caught error) so the
 * box is translated when drawn and follows a language switch. A canceled sweep keeps only its key. A
 * resolver save without an answer also keeps the mode it sent, because that save can still land.
 */
export type StatusCheckRunError =
  | RunWarning
  | { stageKey: string; error: unknown; unansweredMode?: StatusCheckResolverMode }
  | { stageKey: string; canceled: true };

export interface CacheDomainsRefreshedEvent {
  domainsSource: StatusCheckDomainsSource;
}

export interface StatusCheckResolverModeChangedEvent {
  resolverMode: StatusCheckResolverMode;
}

// Browser-side probe ("From this device" card)

export type ClientProbeStatus =
  | 'checking'
  | 'intercepted'
  | 'inconclusive'
  | 'unreachable'
  | 'blocked';

export interface ClientProbeState {
  status: ClientProbeStatus;
  servedBy: string | null;
}

// Resolution ribbon (the tab's signature element)

export type RibbonSegmentStatus =
  // verdict colors, once a sweep has completed
  | 'resolved'
  | 'partial'
  | 'unresolved'
  // intentionally not cached (DISABLE_* in lancache-dns) - neutral, never a problem
  | 'disabled'
  // resolving, but no expected cache IP was known to verify against (v1.3) - info tone, not error
  | 'unverified'
  // live sweep states, while the ribbon doubles as the progress indicator
  | 'pending'
  | 'scanning'
  | 'scanned';

export interface RibbonSegment {
  service: string;
  status: RibbonSegmentStatus;
}

/** Per-domain check line state (DNS, heartbeat, public-edge HTTP/HTTPS). */
export type CheckState = 'pass' | 'warn' | 'fail' | 'info' | 'blocked' | 'neutral';

// The non-running verdict category - drives both the headline text and the glyph so the two
// can never drift (allDisabled deliberately keeps its own text but folds to the neutral glyph,
// same as everything else with nothing to report on).
export type VerdictKind = 'cantVerify' | 'allDisabled' | 'all' | 'none' | 'partial';
