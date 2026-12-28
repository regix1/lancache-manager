// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { getServiceLegendClass } from '@utils/serviceColors';
import type { TabId } from './types';
import { MAX_GAME_SLICES } from './constants';

/**
 * Resolve which CSS color class to apply to a legend row, based on the active tab
 * (games tab uses indexed game palette, hit-ratio uses hit/miss colors,
 * everything else uses the per-service brand swatch).
 */
export function getLegendColorClass(label: string, index: number, activeTab: TabId): string {
  if (activeTab === 'games') {
    // The chart paints the folded "Other" slice with --theme-game-other (useChartData), so the
    // row after the last colored game follows it instead of taking a game color.
    return index >= MAX_GAME_SLICES ? 'legend-color-game-other' : `legend-color-game-${index + 1}`;
  }

  if (activeTab === 'hit-ratio') {
    // Always hits then misses (useChartData); the labels are translated and cannot be matched on.
    return index === 0 ? 'legend-color-cache-hit' : 'legend-color-cache-miss';
  }

  // The label goes in as it came, so this row and the slice beside it look the brand up with the
  // same key. Stripping here only on the legend side could give a row a brand dot beside a gray
  // slice, since the canvas passes the raw service name.
  return getServiceLegendClass(label);
}
