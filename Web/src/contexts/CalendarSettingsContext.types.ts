// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContext } from 'react';

export type WeekStartDay = 'sunday' | 'monday';
export type EventOpacity = 'transparent' | 'solid';
export type EventDisplayStyle = 'spanning' | 'daily';

export interface CalendarSettings {
  // Event appearance
  eventOpacity: EventOpacity;
  eventDisplayStyle: EventDisplayStyle;

  // Calendar view options
  weekStartDay: WeekStartDay;
  showWeekNumbers: boolean;
  showAdjacentMonths: boolean;
  hideEndedEvents: boolean;

  // Density/size
  compactMode: boolean;
}

interface CalendarSettingsContextType {
  settings: CalendarSettings;
  updateSettings: (updates: Partial<CalendarSettings>) => void;
  resetSettings: () => void;
}

export const CalendarSettingsContext = createContext<CalendarSettingsContextType | undefined>(
  undefined
);
