// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

/** Structural corruption inspection strategy. Repeated-MISS requests never carry this field. */
export type StructuralScanMode = 'full' | 'incremental';

export type StructuralEffectiveScanMode = StructuralScanMode | 'baseline';

export type StructuralBaselineStatus = 'stateless' | 'building' | 'ready' | 'incomplete';

/** Durable structural scan state returned for active recovery and terminal continuity. */
export interface StructuralScanSummary {
  scanMode: StructuralScanMode;
  effectiveScanMode: StructuralEffectiveScanMode;
  baselineStatus: StructuralBaselineStatus;
  resumed: boolean;
  filesDiscovered: number;
  filesProcessed: number;
  filesReused: number;
  filesInspected: number;
  filesRevalidated: number;
  invalidFiles: number;
  filesPendingRetry: number;
  filesPruned: number;
  stateEntries: number;
  stateCommitted: boolean;
}
