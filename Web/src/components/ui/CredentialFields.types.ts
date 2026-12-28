// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { AccountMode } from '@utils/accountMode';

/** Which of the credential inputs a change came from. */
export type CredentialField = 'apiKey' | 'username' | 'password';

export interface CredentialFieldsProps {
  accountMode?: AccountMode;
  apiKey: string;
  username: string;
  password: string;
  onChange: (field: CredentialField, value: string) => void;
  /** Runs when Enter is pressed with all three fields filled. */
  onSubmit: () => void;
  /**
   * The API key hint is the one thing that differs per screen: a format example on the settings
   * screens, and wording that changes during a database reset in the sign-in modal.
   */
  apiKeyPlaceholder: string;
  /** Puts the cursor in the API key field on mount. For a screen that opens onto this form. */
  autoFocus?: boolean;
}
