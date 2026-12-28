// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContext } from 'react';

// Time range controls WHEN to look at data
// Event filter (selectedEventIds) controls WHAT data to show (all, or only the downloads inside the event's dates)
export type TimeRange = '1h' | '6h' | '12h' | '24h' | '7d' | '30d' | 'live' | 'custom';

interface TimeFilterContextType {
  timeRange: TimeRange;
  setTimeRange: (range: TimeRange) => void;
  customStartDate: Date | null;
  customEndDate: Date | null;
  setCustomStartDate: (date: Date | null) => void;
  setCustomEndDate: (date: Date | null) => void;
  getTimeRangeInHours: () => number;
  getTimeRangeParams: () => { startTime?: number; endTime?: number };
  // Event filter: optional filter to show only downloads inside the picked events' dates
  // This is independent of time range - you can combine any time range with an event filter
  selectedEventIds: number[];
  setSelectedEventIds: (ids: number[]) => void;
  toggleEventId: (id: number) => void;
  clearEventFilter: () => void;
}

export const TimeFilterContext = createContext<TimeFilterContextType | undefined>(undefined);
