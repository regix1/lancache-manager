// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContext } from 'react';

interface DockerSocketContextType {
  isDockerAvailable: boolean;
  isLoading: boolean;
  /** The sentence for the last failed probe, `null` when the last probe answered. */
  error: string | null;
  refreshDockerStatus: () => Promise<void>;
}

export const DockerSocketContext = createContext<DockerSocketContextType | undefined>(undefined);
