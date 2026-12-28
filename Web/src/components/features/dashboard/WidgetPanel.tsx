// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';

interface WidgetPanelProps {
  children: React.ReactNode;
  /** Frosted-glass surface variant; toggled by the glassmorphism setting at 2 of the 6 sites. */
  glass?: boolean;
  /** Extra classes for a panel-specific layout, e.g. BandwidthTrend's wide variant. */
  className?: string;
}

// Dashboard widget shell. Wraps .widget-card (styles/components/cards.css:91), which carries the
// same background-clip and light-theme shadow rules as .themed-card so a widget panel matches a
// Card panel in the same grid.
export const WidgetPanel: React.FC<WidgetPanelProps> = ({
  children,
  glass = false,
  className = ''
}) => (
  <div className={`widget-card${glass ? ' glass' : ''}${className ? ` ${className}` : ''}`}>
    {children}
  </div>
);
