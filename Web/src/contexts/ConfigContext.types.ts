// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContext } from 'react';
import type { Config } from '../types';

interface ConfigContextType {
  config: Config;
  refreshConfig: () => Promise<void>;
  updateConfig: (patch: Partial<Config> | ((current: Config) => Partial<Config> | null)) => void;
}

export const ConfigContext = createContext<ConfigContextType | undefined>(undefined);
