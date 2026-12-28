// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContext } from 'react';

interface GuestConfigContextType {
  guestDurationHours: number;
  guestModeLocked: boolean;
  isLoading: boolean;
}

export const GuestConfigContext = createContext<GuestConfigContextType | undefined>(undefined);
