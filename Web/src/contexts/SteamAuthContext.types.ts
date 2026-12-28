// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContext } from 'react';
import type { IntegrationAccess } from '../types';

export type SteamAuthMode = 'anonymous' | 'authenticated';

interface SteamAuthContextType {
  steamAuthMode: SteamAuthMode;
  access: IntegrationAccess | null;
  username: string;
  isLoading: boolean;
  revision: number;
  /** The sentence for the last failed status read, `null` after a read that answered. */
  error: string | null;
  refreshSteamAuth: () => Promise<void>;
  setSteamAuthMode: (mode: SteamAuthMode) => void;
  setUsername: (username: string) => void;
}

export const SteamAuthContext = createContext<SteamAuthContextType | undefined>(undefined);
