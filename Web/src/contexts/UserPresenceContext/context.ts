// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContext } from 'react';

/**
 * Live presence of the person using THIS browser tab, as opposed to the server-side view of every
 * session (that one comes from the activity registry via useActivityStatus). Produced by the single
 * app-wide useActivityTracker mount inside UserPresenceProvider.
 */
export interface UserPresence {
  /** True while the tab is visible and real interaction has been seen within the idle timeout. */
  isActive: boolean;
  /** Milliseconds since 1970-01-01 UTC of the most recent interaction observed in this tab. */
  lastActivityTime: number;
}

export const UserPresenceContext = createContext<UserPresence | null>(null);
