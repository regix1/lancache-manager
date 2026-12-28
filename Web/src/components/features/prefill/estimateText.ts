// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { TFunction } from 'i18next';
import { formatBytes } from '@utils/formatters';
import type { EstimatedSize, EstimatedSizeApp } from './types';

/** Why the daemon could not size a selected game, as its selected-apps status names it. */
export type EstimateReasonCode = 'unsupported-os' | 'no-depots' | 'size-failed';

/** The confirm-dialog text for each estimate reason. */
export const ESTIMATE_REASON_KEYS: Record<EstimateReasonCode, string> = {
  'unsupported-os': 'prefill.confirm.unsupportedOs',
  'no-depots': 'prefill.confirm.noDepots',
  'size-failed': 'prefill.confirm.sizeFailed'
};

/** Whether the estimate's 0 bytes stand for sizes the daemon could not read, not for nothing to download. */
export function isSizeUnread(bytes: number, apps: EstimatedSizeApp[] | undefined): boolean {
  return bytes === 0 && !!apps?.some((app) => app.unavailableReasonCode === 'size-failed');
}

/**
 * The estimate line for a selection whose size leaves games out, or null when it covers them all.
 * An all-cached selection says there is nothing to download instead of showing 0 B; any other gives
 * the size once, with the count of cached games and of games whose size the daemon could not read.
 */
export function partialEstimateText(estimate: EstimatedSize, t: TFunction): string | null {
  const apps = estimate.apps ?? [];
  const cached = apps.filter((app) => app.isUpToDate).length;
  const unread = apps.filter((app) => app.unavailableReasonCode === 'size-failed').length;
  if (cached === 0 && unread === 0) return null;
  if (cached === apps.length) return t('prefill.commands.alreadyCached');
  const size =
    cached === 0
      ? formatBytes(estimate.bytes)
      : t('prefill.commands.cachedSkipped', { size: formatBytes(estimate.bytes), count: cached });
  return unread === 0 ? size : t('prefill.commands.sizesUnread', { size, count: unread });
}
