// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { TFunction } from 'i18next';

/** A game's name, or its app number when the source sent none or an empty one. */
export function shownGameName(
  name: string | null | undefined,
  appId: string,
  t: TFunction
): string {
  return name === undefined || name === null || name.trim() === ''
    ? t('prefill.log.unnamedApp', { appId })
    : name;
}
