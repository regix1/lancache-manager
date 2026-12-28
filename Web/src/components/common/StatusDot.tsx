// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import type { StatusDotLevel } from '@utils/statusVariant';

interface StatusDotProps {
  /**
   * The dot's level, read from a record in `utils/statusVariant.ts` (`VARIANT_BY_STATUS`,
   * `PRESENCE_LEVEL`, `CONNECTION_LEVEL`...), never picked by the caller: `info` (blue) means in
   * progress, `success` (green) means finished well or online now.
   */
  tone?: StatusDotLevel;
  /** Accessible label describing what the dot represents (e.g. "Running", "Idle"). */
  label: string;
  className?: string;
}

/**
 * Shared status/presence dot. Reuses the app-wide `.status-dot` base (styles/utilities/patterns.css)
 * so every indicator looks identically still, and its level class draws the color.
 */
const StatusDot: React.FC<StatusDotProps> = ({ tone, label, className }) => (
  <span
    className={`status-dot ${tone ?? ''}${className ? ` ${className}` : ''}`}
    role="img"
    aria-label={label}
  />
);

export default StatusDot;
