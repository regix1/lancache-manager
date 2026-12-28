// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContext } from 'react';
import type { UserPreferences } from '@/types/userPreferences';

interface SessionPreferencesContextType {
  getSessionPreferences: (sessionId: string) => UserPreferences | null;
  currentPreferences: UserPreferences | null;
  /**
   * True until the server sent the current session's row for the first time, by a read or a push. A
   * window without a session has no row to wait for, so it is false there.
   */
  unread: boolean;
  /** The sentence for the current session's last failed preferences read, `null` after one that answered. */
  error: string | null;
  /** Asks again for the current session's preferences; Retry for Display preferences. */
  resyncPreferences: () => void | Promise<void>;
  isLoaded: (sessionId: string) => boolean;
  isLoading: (sessionId: string) => boolean;
  loadSessionPreferences: (sessionId: string) => Promise<void>;
  setOptimisticPreference: <K extends keyof UserPreferences>(
    key: K,
    value: UserPreferences[K]
  ) => void;
  updateSessionPreference: <K extends keyof UserPreferences>(
    sessionId: string,
    key: K,
    value: UserPreferences[K]
  ) => void;
}

export const SessionPreferencesContext = createContext<SessionPreferencesContextType | null>(null);
