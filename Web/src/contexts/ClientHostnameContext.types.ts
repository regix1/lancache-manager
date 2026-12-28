// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContext } from 'react';
import type { ClientHostnamesReason, ClientHostnameSettings } from '@services/api.service';

interface ClientHostnameContextType {
  // Whether the server is looking hostnames up at all (global setting, off by default)
  enabled: boolean;

  // Why the map is empty or partial when a lookup did not turn up a name for every address.
  // 'none' when there is nothing to explain (every address got a name, or the toggle is off).
  reason: ClientHostnamesReason;

  // Which servers the lookup may ask, and whether guests are shown the answers.
  settings: ClientHostnameSettings;

  // Loading/error states
  loading: boolean;
  // True once this viewer's names were read.
  loaded: boolean;
  error: string | null;

  // Helper functions
  getHostnameForIp: (clientIp: string) => string | null;

  // Operations
  refreshHostnames: () => Promise<void>;
  // Both writes resolve false when mock mode refused them, so nothing reached the server.
  setEnabled: (enabled: boolean) => Promise<boolean>;
  // Rejects an address outside the private ranges rather than storing it, so the caller can say so.
  setSettings: (settings: ClientHostnameSettings) => Promise<boolean>;
}

export const ClientHostnameContext = createContext<ClientHostnameContextType | undefined>(
  undefined
);
