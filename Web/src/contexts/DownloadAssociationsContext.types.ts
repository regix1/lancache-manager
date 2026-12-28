// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContext } from 'react';
import type { EventSummary } from '../types';

export interface DownloadAssociations {
  events: EventSummary[];
}

export type AssociationsCache = Record<number, DownloadAssociations>;

interface DownloadAssociationsContextType {
  associations: AssociationsCache;
  loading: boolean;
  fetchAssociations: (downloadIds: number[]) => Promise<void>;
  getAssociations: (downloadId: number) => DownloadAssociations;
  clearCache: () => void;
  /** Increments when cache is invalidated - include in useEffect deps to trigger re-fetch */
  refreshVersion: number;
}

export const DownloadAssociationsContext = createContext<
  DownloadAssociationsContextType | undefined
>(undefined);
