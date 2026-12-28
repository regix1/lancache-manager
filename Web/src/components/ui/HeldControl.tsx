// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';

interface HeldControlProps {
  /** Whether the value the control shows has been read. */
  ready: boolean;
  /** Places the bar's box as the control places itself, for example `flex-1`. */
  className?: string;
  children: React.ReactNode;
}

/**
 * Stands a loading bar in the place of a control whose value is not read yet, so it never shows a
 * value nobody saved. The hidden control gives the bar its height and its width, so nothing around
 * it moves when the value arrives.
 */
export const HeldControl: React.FC<HeldControlProps> = ({ ready, className, children }) =>
  ready ? (
    children
  ) : (
    <div className={`relative ${className ?? ''}`}>
      <div className="invisible" aria-hidden="true">
        {children}
      </div>
      <span className="absolute inset-0 themed-button-radius skeleton-shimmer" aria-hidden="true" />
    </div>
  );
