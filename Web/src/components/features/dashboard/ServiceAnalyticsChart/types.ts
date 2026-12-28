// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { ReactNode } from 'react';
import type { ServiceStat } from '@/types';

export type TabId = 'service' | 'hit-ratio' | 'bandwidth' | 'misses' | 'games';

export interface ChartDataset {
  id: string;
  data: number[];
  originalData?: number[];
  backgroundColor: string[];
  borderColor: string;
  borderWidth: number;
  spacing?: number;
  hoverOffset?: number;
}

export interface ChartData {
  labels: string[];
  datasets: ChartDataset[];
  total: number;
  isEmpty: boolean;
  gameSliceExtras?: GameSliceExtra[];
}

export interface LegendItem {
  label: string;
  value: number;
  percentage: number;
  valueLabel?: string;
  colorClassName?: string;
}

export interface ServiceAnalyticsChartProps {
  serviceStats: ServiceStat[];
  /** The dashboard's range chip, shown at the card's foot; the live range shows a dot by the title instead. */
  badge?: ReactNode;
  glassmorphism?: boolean;
  loading?: boolean;
  onExpandedChange?: (expanded: boolean) => void;
}

export interface GameSliceExtra {
  cacheFiles: number;
  service: string;
}

export interface DoughnutChartProps {
  labels: string[];
  datasets: ChartDataset[];
  total: number;
  centerLabel: string;
  gameSliceExtras?: GameSliceExtra[];
  ariaLabel: string;
}

export interface ChartLegendProps {
  items: LegendItem[];
}
