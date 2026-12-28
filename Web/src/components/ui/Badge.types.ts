// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { ReactNode } from 'react';

export type StatusLevel =
  | 'error'
  | 'warning'
  | 'success'
  | 'info'
  | 'neutral'
  | 'waiting'
  | 'repairing';

export type BadgeVariant = StatusLevel | 'waiting-outline';

export interface BadgeProps {
  variant: BadgeVariant;
  children: ReactNode;
  className?: string;
  /** Accessible name for badges whose text alone is not self-describing (a bare count). */
  ariaLabel?: string;
  /** Renders a button with the same pill chrome so a clickable chip matches its static twin. */
  onClick?: () => void;
}
