// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

/** The key the server sends for an import a person canceled. */
export const IMPORT_CANCELED_STAGE_KEY = 'management.database.import.canceledWithCount';

export interface ImportResult {
  /** English text for logs and older callers; the browser shows {@link stageKey}. */
  message: string;
  /** i18n key for the headline, interpolated from the counts below. */
  stageKey: string;
  totalRecords: number;
  imported: number;
  skipped: number;
  errors: number;
}

export interface ValidationResult {
  valid: boolean;
  /** English text for logs; on a failure it is the driver's own text, shown as `{{detail}}`. */
  message: string;
  /** i18n key for the shown sentence, interpolated with `detail` from {@link message}. */
  stageKey: string;
  recordCount?: number;
}
