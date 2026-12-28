// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContext } from 'react';
import type { OperationStatus } from '@/types/operations';
import type { MappingStageContext } from '@contexts/SignalRContext/types';

/** The scan phase `/api/depots/rebuild/progress` answers with (the server's `DepotScanPhase`). */
type DepotScanPhase =
  | 'idle'
  | 'connecting'
  | 'processing'
  | 'saving'
  | 'resolvingOrphans'
  | 'importing'
  | 'applyingMappings'
  | 'authenticating'
  | 'refreshingCatalog'
  | 'completed'
  | 'canceled'
  | 'failed'
  | 'unknown';

/**
 * PICS Progress Interface
 * Matches the structure returned by /api/depots/rebuild/progress
 */
export interface PicsProgress {
  // Core status: the polled scan phase, or the run status a depot mapping event carried
  isProcessing: boolean;
  status: DepotScanPhase | OperationStatus;
  // The step the last depot mapping event named, drawn through the translator
  stageKey?: string;
  context?: MappingStageContext | null;

  // Progress metrics
  totalApps: number;
  processedApps: number;
  totalBatches: number;
  processedBatches: number;
  progressPercent: number;

  // Depot information
  depotMappingsFound: number;
  depotMappingsFoundInSession?: number;

  // Scheduling (what the API actually returns)
  crawlIntervalHours: number;
  crawlIncrementalMode: boolean | string; // true (incremental), false (full), or "github" (PICS only)
  lastCrawlTime?: string; // ISO 8601 datetime string
  nextCrawlIn?: number; // Seconds remaining until next crawl

  // Additional metadata
  startTime?: string;
  lastChangeNumber?: number;
  failedBatches?: number;
  remainingApps?: number;

  // Scan flags
  isReady?: boolean;
  lastScanWasForced?: boolean;
  automaticScanSkipped?: boolean;

  // Connection status
  isConnected?: boolean;

  // Web API availability (for Full/Incremental scans)
  isWebApiAvailable?: boolean;

  // Error handling
  errorMessage?: string | null;
}

interface PicsProgressContextType {
  progress: PicsProgress | null;
  isLoading: boolean;
  isProgressKnown: boolean;
  refreshProgress: () => Promise<void>;
  updateProgress: (updater: (prev: PicsProgress | null) => PicsProgress | null) => void;
  /** Drops every progress read still out, for a caller that reads again; that read ends the wait. */
  dropProgressReads: () => void;
}

export const PicsProgressContext = createContext<PicsProgressContextType | undefined>(undefined);
