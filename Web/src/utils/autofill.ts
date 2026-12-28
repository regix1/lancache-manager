// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

/** Non-login fields must not be treated as saved or generated account credentials. */
export const noAutofill = {
  autoComplete: 'off',
  'data-bwignore': 'true',
  'data-1p-ignore': 'true'
} as const;
