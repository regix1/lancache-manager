// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContext } from 'react';
import type { LogEntry, LogEntryType } from '@components/features/prefill/ActivityLog.utils';
import type { PrefillRun } from '@components/features/prefill/hooks/prefillTypes';

interface PrefillContextType {
  runCompletions: PrefillRun[];
  recordRunCompletion: (run: PrefillRun) => void;
  dismissRunCompletion: (run: PrefillRun) => void;
  isRunCompletionDismissed: (run: PrefillRun) => boolean;
  logEntries: LogEntry[];
  addLog: (type: LogEntryType, message: string, details?: string) => void;
  clearLogs: () => void;
  // Clear all prefill-related storage (for session end/cleanup)
  clearAllPrefillStorage: () => void;
}

export const PrefillContext = createContext<PrefillContextType | undefined>(undefined);
