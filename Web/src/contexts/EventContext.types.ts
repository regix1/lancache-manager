// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContext } from 'react';
import type { Event, CreateEventRequest, UpdateEventRequest, SaveResult } from '../types';

interface EventContextType {
  // Event data
  events: Event[];
  activeEvents: Event[];

  // Loading/error states
  loading: boolean;
  error: string | null;

  // CRUD operations
  createEvent: (data: CreateEventRequest) => Promise<Event>;
  updateEvent: (id: number, data: UpdateEventRequest) => Promise<SaveResult<Event, Event>>;
  deleteEvent: (id: number) => Promise<void>;
  refreshEvents: () => Promise<void>;
}

export const EventContext = createContext<EventContextType | undefined>(undefined);
