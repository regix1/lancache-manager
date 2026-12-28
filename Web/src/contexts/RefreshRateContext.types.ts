// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContext } from 'react';
import type { RefreshRate } from '@utils/constants';

interface RefreshRateContextType {
  refreshRate: RefreshRate;
  setRefreshRate: (rate: RefreshRate) => void;
  getRefreshInterval: () => number;
  isControlledByAdmin: boolean; // True when the admin has locked the refresh rate for this guest or user-role session, and while that session's own preferences have not been read yet
  systemRate: RefreshRate | null; // The install-wide rate an account follows while its session has no rate of its own; null until it was read
  error: string | null; // Why the last settings read failed; null once a read succeeds
  reload: () => Promise<void>;
}

export const RefreshRateContext = createContext<RefreshRateContextType | undefined>(undefined);
