// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { Tooltip } from '@components/ui/Tooltip';

interface NginxReopenActionGateProps {
  available: boolean;
  tooltip: string;
  position?: 'top' | 'bottom' | 'left' | 'right';
  className?: string;
  children: React.ReactNode;
}

export const NginxReopenActionGate: React.FC<NginxReopenActionGateProps> = ({
  available,
  tooltip,
  position = 'top',
  className = 'inline-flex',
  children
}) => {
  if (available && tooltip.length === 0) {
    return <>{children}</>;
  }

  return (
    <Tooltip content={tooltip} position={position} className={className}>
      {children}
    </Tooltip>
  );
};
