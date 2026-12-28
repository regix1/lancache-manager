// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContext } from 'react';

export interface WizardStateUpdate {
  currentSetupStep?: string | null;
  dataSourceChoice?: string | null;
  completedPlatforms?: string | null;
}

export type PostgresMode = 'embedded' | 'external';

export interface SetupStatus {
  isCompleted: boolean;
  hasProcessedLogs: boolean;
  needsPostgresCredentials: boolean;
  /** Whether any account exists. Null when the server could not read the account table. */
  accountExists: boolean | null;
  /** Whether the post-start recovery window is open for the main administrator. */
  mainAdminRecoveryAvailable: boolean;
  currentSetupStep: string | null;
  dataSourceChoice: string | null;
  completedPlatforms: string | null;
  mode: PostgresMode;
  postgresHost: string | null;
  postgresPort: number | null;
  postgresDatabase: string | null;
  postgresUser: string | null;
}

interface SetupStatusContextType {
  setupStatus: SetupStatus | null;
  /**
   * True once the status route has actually answered. While false, `setupStatus` may still be
   * non-null: a failed call falls back to a placeholder so the wizard gate stays closed on a
   * genuine first run, and that placeholder reads `isCompleted: false` like a real incomplete
   * setup. Anything deciding what a configured install may do must gate on THIS, not on
   * `setupStatus !== null`, or one failed request makes a working install look unconfigured.
   */
  isSetupStatusKnown: boolean;
  isLoading: boolean;
  /**
   * The sentence for the last failed setup-status read, `null` after a read that answered.
   * AppSetup shows it on the startup card while no read has ever answered.
   */
  error: string | null;
  refreshSetupStatus: () => Promise<void>;
  markSetupCompleted: () => void;
  /** Resolves false once every try failed. The caller tells the person, since the save may have landed. */
  updateWizardState: (updates: WizardStateUpdate) => Promise<boolean>;
}

export const SetupStatusContext = createContext<SetupStatusContextType | undefined>(undefined);
