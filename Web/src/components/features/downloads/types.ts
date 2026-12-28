// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { FailureAttempt } from '@utils/failureAttempt';
import type { Download, DownloadGroup } from '../../../types';

/** Why the sessions of a group could not be read. */
export interface ExpandFailure extends FailureAttempt {
  groupId: string;
}

export type HeaderRowKind = 'multiple' | 'single' | 'individual';

export type FlatRow =
  | { kind: 'header'; id: string; variant: HeaderRowKind }
  | { kind: 'item'; id: string; item: Download | DownloadGroup };

/** The card view's grid for each card size; its columns and gaps are in `downloads.css`. */
export const CARD_GRID_CLASS: Record<'small' | 'medium' | 'large', string> = {
  small: 'card-grid-container card-size-small',
  medium: 'card-grid-container',
  large: 'card-grid-container card-size-large'
};
