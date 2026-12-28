// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContext } from 'react';

interface MockModeContextType {
  mockMode: boolean;
  setMockMode: (mode: boolean) => void;
}

export const MockModeContext = createContext<MockModeContextType | undefined>(undefined);
