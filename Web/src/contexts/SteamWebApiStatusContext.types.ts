// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContext } from 'react';
import type { SteamWebApiStatus } from '@hooks/useSteamWebApiStatus';

interface SteamWebApiStatusContextType {
  status: SteamWebApiStatus | null;
  loading: boolean;
  error: string | null;
  refresh: () => Promise<void>;
}

export const SteamWebApiStatusContext = createContext<SteamWebApiStatusContextType | undefined>(
  undefined
);
